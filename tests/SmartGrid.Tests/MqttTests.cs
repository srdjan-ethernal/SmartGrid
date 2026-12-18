using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Scada;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>A broker of one connection for the tests: answers CONNECT and SUBSCRIBE, then sends what it is given.</summary>
internal sealed class MqttTestBroker : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _run;
    private readonly System.Threading.Channels.Channel<byte[]> _outgoing = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();
    public byte RefuseWith { get; init; }
    public List<string> Subscribed { get; } = [];
    public List<(string? User, string? Password)> Logins { get; } = [];
    public List<int> Acknowledged { get; } = [];
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public MqttTestBroker(byte refuseWith = 0)
    {
        RefuseWith = refuseWith;
        _listener.Start();
        _run = Task.Run(RunAsync);
    }

    public void Publish(string topic, string payload, int qos = 0, int id = 0) => _outgoing.Writer.TryWrite(MqttPacket.PublishPacket(topic, Encoding.UTF8.GetBytes(payload), qos, id));

    private async Task RunAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                var stream = client.GetStream();
                if (await MqttPacket.ReadAsync(stream, _stop.Token) is not { } connect) continue;
                Logins.Add(Login(connect.Body));
                await stream.WriteAsync(MqttPacket.Frame(MqttPacket.ConnAck, [0, RefuseWith]), _stop.Token);
                if (RefuseWith != 0) continue;
                using var session = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                var send = Task.Run(async () =>
                {
                    await Ready.Task.WaitAsync(session.Token);
                    await foreach (var packet in _outgoing.Reader.ReadAllAsync(session.Token)) await stream.WriteAsync(packet, session.Token);
                });
                while (await MqttPacket.ReadAsync(stream, _stop.Token) is { } packet)
                {
                    switch (packet.Header & 0xF0)
                    {
                        case MqttPacket.Subscribe & 0xF0:
                            var at = 2;
                            while (at < packet.Body.Length)
                            {
                                var length = packet.Body[at] << 8 | packet.Body[at + 1];
                                Subscribed.Add(Encoding.UTF8.GetString(packet.Body, at + 2, length));
                                at += 3 + length;
                            }
                            await stream.WriteAsync(MqttPacket.Frame(MqttPacket.SubAck, [packet.Body[0], packet.Body[1], 1]), _stop.Token);
                            Ready.TrySetResult();
                            break;
                        case MqttPacket.PingReq:
                            await stream.WriteAsync(MqttPacket.Frame(MqttPacket.PingResp), _stop.Token);
                            break;
                        case MqttPacket.PubAck:
                            lock (Acknowledged) Acknowledged.Add(packet.Body[0] << 8 | packet.Body[1]);
                            break;
                    }
                }
                await session.CancelAsync();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException) { }
    }

    private static (string?, string?) Login(byte[] body)
    {
        var at = 2 + (body[0] << 8 | body[1]) + 1;
        var flags = body[at];
        at += 3;
        string Next()
        {
            var length = body[at] << 8 | body[at + 1];
            var text = Encoding.UTF8.GetString(body, at + 2, length);
            at += 2 + length;
            return text;
        }
        Next();
        return ((flags & 0x80) != 0 ? Next() : null, (flags & 0x40) != 0 ? Next() : null);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try { await _run; } catch (Exception ex) when (ex is OperationCanceledException or SocketException) { }
    }
}

public class MqttTests
{
    [Fact]
    public async Task The_subscriber_logs_in_subscribes_answers_qos1_and_hands_over_the_messages()
    {
        await using var broker = new MqttTestBroker();
        var received = System.Threading.Channels.Channel.CreateUnbounded<MqttMessage>();
        var subscriber = new MqttSubscriber("127.0.0.1", broker.Port, "dms-test", ["dms/#", "senzori/+/temp"], "dms", "probna");
        var states = new List<bool>();
        subscriber.StateChanged += (up, _) => { lock (states) states.Add(up); };
        subscriber.Received += m => received.Writer.TryWrite(m);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = subscriber.RunAsync(stop.Token);

        broker.Publish("dms/Z13/temperatura", "71.5");
        broker.Publish("dms/Z13/vrata", "{\"value\":\"open\",\"time\":\"2026-12-18T20:00:00Z\"}", qos: 1, id: 7);
        var first = await received.Reader.ReadAsync(stop.Token);
        var second = await received.Reader.ReadAsync(stop.Token);
        Assert.Equal(("dms/Z13/temperatura", "71.5"), (first.Topic, first.Text));
        Assert.Equal("dms/Z13/vrata", second.Topic);
        Assert.Equal(["dms/#", "senzori/+/temp"], broker.Subscribed);
        Assert.Equal(("dms", "probna"), Assert.Single(broker.Logins));
        for (var i = 0; i < 50 && broker.Acknowledged.Count == 0; i++) await Task.Delay(20);
        lock (broker.Acknowledged) Assert.Equal([7], broker.Acknowledged);
        lock (states) Assert.Equal([true], states);
        await stop.CancelAsync();
        await run;
    }

    [Fact]
    public async Task A_refused_login_is_reported_in_plain_words_and_tried_again()
    {
        await using var broker = new MqttTestBroker(refuseWith: 4);
        var reasons = System.Threading.Channels.Channel.CreateUnbounded<string?>();
        var subscriber = new MqttSubscriber("127.0.0.1", broker.Port, "dms-test", ["dms/#"], "dms", "pogresna");
        subscriber.StateChanged += (up, reason) => { if (!up) reasons.Writer.TryWrite(reason); };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var run = subscriber.RunAsync(stop.Token);
        Assert.Contains("pogrešno korisničko ime ili lozinka", await reasons.Reader.ReadAsync(stop.Token));
        Assert.Contains("pogrešno", await reasons.Reader.ReadAsync(stop.Token));
        await stop.CancelAsync();
        await run;
        Assert.True(broker.Logins.Count >= 2);
    }

    [Fact]
    public void Payloads_are_read_as_numbers_states_or_json()
    {
        var now = new DateTime(2026, 12, 18, 20, 0, 0, DateTimeKind.Utc);
        SensorReading? Read(string text) => SensorRules.Parse(Encoding.UTF8.GetBytes(text), now);
        Assert.Equal(63.5, Read("63,5")!.Value);
        Assert.Equal(1, Read("OPEN")!.Value);
        Assert.Equal(0, Read("zatvorena")!.Value);
        Assert.Equal(88, Read("{\"temp\":1,\"v\":88}")!.Value);
        Assert.Equal(1, Read("{\"state\":true}")!.Value);
        Assert.Equal(now.AddMinutes(-3), Read("{\"value\":5,\"ts\":" + (now.AddMinutes(-3) - DateTime.UnixEpoch).TotalSeconds + "}")!.At);
        // A clock ahead is not believed.
        Assert.Equal(now, Read("{\"value\":5,\"time\":\"2027-01-01T00:00:00Z\"}")!.At);
        Assert.Null(Read("nešto"));
        Assert.Null(Read("{\"x\":1}"));
        Assert.Null(Read("NaN"));
    }

    [Fact]
    public void Limits_give_warnings_and_alarms_and_silence_is_noticed()
    {
        var now = new DateTime(2026, 12, 18, 20, 0, 0, DateTimeKind.Utc);
        SensorState State(SensorKind kind, double value, double? warn = null, double? alarm = null, int minutesAgo = 1) =>
            SensorRules.State(new SensorRow { Topic = $"t/{kind}/{value}", Station = "Z13", Kind = kind, Name = "x", WarnAbove = warn, AlarmAbove = alarm }, new(value, "", now.AddMinutes(-minutesAgo)), now);
        Assert.Null(State(SensorKind.TransformerTemperature, 70).Alarm);
        Assert.Equal(Severity.Warning, State(SensorKind.TransformerTemperature, 90).Alarm);
        Assert.Equal(Severity.Critical, State(SensorKind.TransformerTemperature, 101).Alarm);
        Assert.Null(State(SensorKind.TransformerTemperature, 90, warn: 95, alarm: 110).Alarm);
        Assert.Equal(Severity.Warning, State(SensorKind.Door, 1).Alarm);
        Assert.Equal(Severity.Critical, State(SensorKind.FaultIndicator, 1).Alarm);
        Assert.Equal(Severity.Warning, State(SensorKind.Voltage, 200).Alarm);
        Assert.Null(State(SensorKind.Current, 900).Alarm);
        Assert.Equal(Severity.Critical, State(SensorKind.Current, 900, alarm: 800).Alarm);
        var silent = State(SensorKind.Door, 1, minutesAgo: 46);
        Assert.Null(silent.Alarm);
        Assert.StartsWith("ne javlja", silent.Status);

        var alarms = SensorRules.Alarms([State(SensorKind.FaultIndicator, 1), silent], connected: true);
        Assert.Contains("kvar je iza ove stanice", alarms["t/FaultIndicator/1"].Text);
        Assert.Equal("Senzora koji se ne javljaju: 1", alarms["silent"].Text);
        Assert.False(SensorRules.Alarms([silent], connected: false).ContainsKey("silent"));
    }
}

public class SensorDeskTests : AppTest
{
    [Fact]
    public async Task Sensors_are_registered_read_from_the_broker_and_their_alarms_reach_the_alarm_list()
    {
        var app = Start();
        var services = app.Services;
        var (host, database, hub) = (services.GetRequiredService<GridHost>(), services.GetRequiredService<IDbContextFactory<DmsDb>>(), services.GetRequiredService<SensorHub>());
        var engine = host.Current;
        SensorDesk Desk(AccessGuard guard) => new(guard, host, engine, hub, database);
        var dispatcher = Desk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        var viewer = Desk(await WebTests.SignInAsync(app, "vid", Roles.Viewer));

        Assert.False((await viewer.SaveAsync(null, "dms/Z13/temp", "Z13", SensorKind.TransformerTemperature, "", 15, null, null)).Ok);
        Assert.False((await dispatcher.SaveAsync(null, "dms/#", "Z13", SensorKind.Door, "", 15, null, null)).Ok);
        Assert.False((await dispatcher.SaveAsync(null, "dms/X/temp", "NEMA", SensorKind.Door, "", 15, null, null)).Ok);
        Assert.True((await dispatcher.SaveAsync(null, "dms/Z13/temp", "Z13", SensorKind.TransformerTemperature, "", 15, null, null)).Ok);
        Assert.True((await dispatcher.SaveAsync(null, "dms/Z13/fpi", "Z13", SensorKind.FaultIndicator, "Indikator izvoda", 5, null, null)).Ok);
        Assert.False((await dispatcher.SaveAsync(null, "dms/Z13/fpi", "Z14", SensorKind.Door, "", 15, null, null)).Ok);

        var now = DateTime.UtcNow;
        hub.SetState(true, null);
        hub.Take(new("dms/Z13/temp", Encoding.UTF8.GetBytes("104")), now);
        hub.Take(new("dms/Z13/fpi", Encoding.UTF8.GetBytes("1")), now);
        hub.Take(new("dms/Z99/vlaga", Encoding.UTF8.GetBytes("55")), now);
        await SensorWatch.RunAsync(host, hub, database, now);

        var alarms = engine.Snapshot.Alarms.Where(a => a.Key.StartsWith("sensor:")).ToList();
        Assert.Contains(alarms, a => a.Key == "sensor:dms/Z13/temp" && a.Severity == Severity.Critical && a.Text.Contains("104"));
        Assert.Contains(alarms, a => a.Key == "sensor:dms/Z13/fpi" && a.Text.Contains("kvar je iza ove stanice"));
        var view = (await viewer.ViewAsync())!;
        Assert.Equal(2, view.Sensors.Count);
        Assert.Equal("dms/Z99/vlaga", Assert.Single(view.Unknown).Topic);
        await using (var db = await database.CreateDbContextAsync())
            Assert.Equal(104, db.Sensors.Single(s => s.Topic == "dms/Z13/temp").LastValue);

        hub.Take(new("dms/Z13/temp", Encoding.UTF8.GetBytes("65")), now.AddSeconds(5));
        await SensorWatch.RunAsync(host, hub, database, now.AddSeconds(5));
        Assert.DoesNotContain(engine.Snapshot.Alarms, a => a.Key == "sensor:dms/Z13/temp" && a.ClearedAt is null);

        var id = view.Sensors.Single(s => s.Sensor.Topic == "dms/Z13/fpi").Sensor.Id;
        Assert.True((await dispatcher.RemoveAsync(id)).Ok);
        Assert.Single((await viewer.ViewAsync())!.Sensors);
    }
}

public class IslandDeskTests : AppTest
{
    [Fact]
    public async Task A_battery_is_offered_for_a_dead_part_and_the_island_is_followed_until_it_ends()
    {
        var app = Start();
        var services = app.Services;
        var (host, database) = (services.GetRequiredService<GridHost>(), services.GetRequiredService<IDbContextFactory<DmsDb>>());
        var engine = host.Current;
        IslandDesk Desk(AccessGuard guard) => new(guard, host, engine, database);
        var dispatcher = Desk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        var viewer = Desk(await WebTests.SignInAsync(app, "vid", Roles.Viewer));

        Assert.False((await viewer.SaveBatteryAsync(null, "Z25", "BAT-1", 6000, 8000, 80)).Ok);
        Assert.False((await dispatcher.SaveBatteryAsync(null, "NEMA", "BAT-1", 6000, 8000, 80)).Ok);
        Assert.True((await dispatcher.SaveBatteryAsync(null, "Z25", "BAT-1", 6000, 8000, 80)).Ok);
        Assert.Empty((await viewer.ViewAsync())!.Cases); // the station has supply

        Assert.True(engine.Operate(engine.Model.SwitchById("TSZ/Z21").Index, false, "ana").Ok);
        var view = (await viewer.ViewAsync())!;
        var (battery, island) = Assert.Single(view.Cases);
        Assert.True(island.Fits, string.Join(" ", island.Problems));
        Assert.False((await viewer.StartAsync(battery.Id)).Ok);
        var started = await dispatcher.StartAsync(battery.Id);
        Assert.True(started.Ok, started.Message);
        Assert.False((await dispatcher.StartAsync(battery.Id)).Ok);

        view = (await viewer.ViewAsync())!;
        Assert.Empty(view.Cases);
        var running = Assert.Single(view.Running);
        Assert.Equal(island.Customers, running.Run.Customers);
        Assert.False((await dispatcher.RemoveBatteryAsync(battery.Id)).Ok);

        // Three hours later less is left.
        var later = IslandDesk.Follow(running.Run, island, running.Run.StartedAt.AddHours(3));
        Assert.True(later.RemainingKwh < running.Run.UsableKwh);

        var ended = await dispatcher.EndAsync(running.Run.Id, "vraćeno napajanje");
        Assert.True(ended.Ok, ended.Message);
        view = (await viewer.ViewAsync())!;
        Assert.Empty(view.Running);
        Assert.Equal("vraćeno napajanje", Assert.Single(view.Ended).Note);
        Assert.True(view.Batteries.Single().SocPercent <= 80);
    }
}

public class FaultRecordingDeskTests : AppTest
{
    [Fact]
    public async Task A_recording_is_stored_its_feeder_guessed_and_the_fault_located()
    {
        var app = Start();
        var services = app.Services;
        var (host, database) = (services.GetRequiredService<GridHost>(), services.GetRequiredService<IDbContextFactory<DmsDb>>());
        var engine = host.Current;
        FaultRecordingDesk Desk(AccessGuard guard) => new(guard, host, engine, database);
        var dispatcher = Desk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        var viewer = Desk(await WebTests.SignInAsync(app, "vid", Roles.Viewer));
        var c = ComtradeTests.Channels("BC");
        var (cfg, dat) = (ComtradeTests.Cfg(c[0].Length), ComtradeTests.AsciiDat(c));

        Assert.False((await viewer.AddAsync("z1.cfg", cfg, dat, false, null)).Result.Ok);
        Assert.False((await dispatcher.AddAsync("lose", "nije cfg", dat, false, null)).Result.Ok);
        var (added, id) = await dispatcher.AddAsync("z1", cfg, dat, false, null);
        Assert.True(added.Ok, added.Message);
        var list = (await viewer.ListAsync())!;
        Assert.Equal("Z1", Assert.Single(list).Feeder);

        var open = (await viewer.OpenAsync(id!.Value))!;
        Assert.Equal("dvopolni", open.Analysis.Kind);
        Assert.NotNull(open.Location);
        Assert.False((await dispatcher.SetFeederAsync(id.Value, "NEMA")).Ok);
        Assert.True((await dispatcher.SetFeederAsync(id.Value, null)).Ok);
        Assert.Null((await viewer.OpenAsync(id.Value))!.Location);
        Assert.False((await viewer.DeleteAsync(id.Value)).Ok);
        Assert.True((await dispatcher.DeleteAsync(id.Value)).Ok);
        Assert.Empty((await viewer.ListAsync())!);
    }
}

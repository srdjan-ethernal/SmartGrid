using System.Text;
using SmartGrid.Core;
using SmartGrid.Scada;

namespace SmartGrid.Tests;

[Collection(RealTime.Name)]
public class Dnp3Tests
{
    private static readonly GridModel Sample = SampleGrid.Create();

    [Fact]
    public void Crc_is_the_one_of_the_standard()
    {
        Assert.Equal(0xEA82, Dnp3Link.Crc(Encoding.ASCII.GetBytes("123456789")));
    }

    [Fact]
    public async Task Long_fragment_crosses_the_link_in_segments_and_comes_back_whole()
    {
        var pipe = new MemoryStream();
        var data = Enumerable.Range(0, 700).Select(i => (byte)i).ToArray();
        await new Dnp3Link(pipe, master: true).SendAsync(10, 1, data, CancellationToken.None);
        pipe.Position = 0;
        var received = await new Dnp3Link(pipe, master: false).ReceiveAsync(CancellationToken.None);
        Assert.Equal((10, 1), (received.Destination, received.Source));
        Assert.Equal(data, received.Data);
    }

    [Fact]
    public void Answer_objects_are_read_with_their_quality_and_time()
    {
        byte[] answer =
        [
            0xC0, 0x81, 0x00, 0x00,
            3, 2, 0x00, 4, 5, 0x81, 0x41, // positions 4 closed, 5 open
            30, 5, 0x28, 1, 0, 9, 0, 0x01, 0, 0, 0x48, 0x42, // analog 9 = 50
            30, 2, 0x17, 1, 3, 0x05, 0x10, 0x00, // analog 3 = 16, communication lost: doubtful
            32, 7, 0x28, 1, 0, 9, 0, 0x01, 0, 0, 0x96, 0x42, 0x10, 0x27, 0, 0, 0, 0, // event 75 at 10 s after 1970
        ];
        var r = Dnp3Objects.Parse(answer);
        Assert.Null(r.Unreadable);
        Assert.Equal([(false, 4, 1.0, true), (false, 5, 0.0, true), (true, 9, 50.0, true), (true, 3, 16.0, false), (true, 9, 75.0, true)],
            r.Points.Select(p => (p.Measured, p.Index, p.Reading.Value, p.Reading.Good)));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(10).LocalDateTime, r.Points[^1].Reading.DeviceTime);
        Assert.Equal("uređaj šalje objekat 99 varijantu 1, koju sistem ne čita", Dnp3Objects.Parse([0xC0, 0x81, 0, 0, 99, 1, 0x07, 1, 0]).Unreadable);
    }

    [Fact]
    public async Task Master_reads_all_values_then_changes_and_sends_commands_with_select()
    {
        await using var station = new Dnp3Outstation();
        station.SetDouble(20, 0, closed: true, eventToo: false);
        station.SetAnalog(20, 0, 230.5f);
        var operated = new List<(int, int, bool)>();
        station.Operated = (s, i, close) => { lock (operated) operated.Add((s, i, close)); return (byte)(i == 9 ? 7 : 0); };
        var master = new Dnp3Master("127.0.0.1", station.Port, [20]);
        var values = new Dictionary<(bool, int), Reading>();
        master.Received += (s, points) => { lock (values) foreach (var p in points) values[(p.Measured, p.Index)] = p.Reading; };
        using var stop = new CancellationTokenSource();
        var run = master.RunAsync(stop.Token);
        try
        {
            await Until(() => values.ContainsKey((true, 0)) && values.ContainsKey((false, 0)), "all values");
            Assert.Equal(1, values[(false, 0)].Value);
            Assert.Equal(230.5, values[(true, 0)].Value, 3);
            await Until(() => station.Restarts == 1, "restart cleared");

            station.SetDouble(20, 0, closed: false);
            await Until(() => values[(false, 0)].Value == 0, "event");
            Assert.NotNull(values[(false, 0)].DeviceTime);

            var reply = await master.CommandAsync(new CommandPoint(20, 3, Double: true, Select: true), close: true, CancellationToken.None);
            Assert.Equal(CommandOutcome.Accepted, reply.Outcome);
            var refused = await master.CommandAsync(new CommandPoint(20, 9, Double: false, Select: false), close: false, CancellationToken.None);
            Assert.Equal((CommandOutcome.Rejected, "aparat je na lokalnom upravljanju"), (refused.Outcome, refused.Text));
            Assert.Equal([(20, 3, true), (20, 9, false)], operated);
        }
        finally
        {
            await stop.CancelAsync();
            await run;
        }
    }

    [Fact]
    public void Binary_and_analog_inputs_of_dnp3_may_have_the_same_index()
    {
        var config = Dnp3Config(0, out _);
        var (map, problems) = FieldMap.Create(config, Sample, trial: false);
        Assert.DoesNotContain(problems, p => p.Error);
        var keys = map!.Values[0].Keys.ToList();
        Assert.Contains(keys, k => k.Address == 0);
        Assert.Contains(keys, k => k.Address == (0 | FieldMap.AnalogPoints));

        var wrong = config with { Signals = [.. config.Signals, config.Signals[0] with { Address = 70_000 }] };
        Assert.Contains(FieldMap.Create(wrong, Sample, trial: false).Problems, p => p.Text.Contains("indeks tačke"));
    }

    [Fact]
    public async Task Engine_follows_a_dnp3_station_and_commands_it()
    {
        await using var station = new Dnp3Outstation();
        var config = Dnp3Config(station.Port, out var points);
        var (map, problems) = FieldMap.Create(config, Sample, trial: false);
        Assert.DoesNotContain(problems, p => p.Error);
        var normal = Sample.NormalState();
        foreach (var (signal, (address, index)) in points)
        {
            if (signal.Kind == SignalKind.Position) station.SetDouble(address, index, normal[Sample.SwitchById(signal.Element).Index], eventToo: false);
            else if (signal.Kind is SignalKind.Trip or SignalKind.Indicator) station.SetBinary(address, index, false, eventToo: false);
            else if (signal.Kind.IsMeasured()) station.SetAnalog(address, index, signal.Kind == SignalKind.Voltage ? 10.2f : 50f);
        }
        station.Operated = (address, index, close) =>
        {
            var position = points.First(p => p.Value == (address, index) && p.Key.Kind == SignalKind.Command).Key.Element;
            var at = points.First(p => p.Key.Element == position && p.Key.Kind == SignalKind.Position).Value;
            station.SetDouble(at.Address, at.Index, close);
            return 0;
        };
        var engine = new GridEngine(map!.Model, DateTime.Now, live: map.Setup);
        await using var session = new ScadaSession(engine, map);
        using var stop = new CancellationTokenSource();
        var clock = Task.Run(async () => { while (!stop.IsCancellationRequested) { engine.Tick(TimeSpan.Zero, DateTime.Now); await Task.Delay(100); } });
        try
        {
            await Until(() => engine.Snapshot.Live!.Positions.All(p => p != PositionQuality.Unknown), "all positions", engine);
            Assert.True(engine.SetControl(true, "admin").Ok);
            var sw = Sample.SwitchById("Z13/Z16");
            Assert.True(engine.Operate(sw.Index, false, "admin").Ok);
            await Until(() => !engine.Snapshot.IsClosed(sw.Index) && engine.Snapshot.Live!.Pending.Count == 0, "the switch opened", engine);
            Assert.Empty(session.Problems);
        }
        finally
        {
            await stop.CancelAsync();
            await clock;
        }
    }

    /// <summary>
    /// The proposed list on one DNP3 connection: every substation is an outstation behind it, and binary and analog inputs are
    /// numbered from 0 each, so that they share indices.
    /// </summary>
    private static ScadaConfig Dnp3Config(int port, out Dictionary<ScadaSignal, (int Address, int Index)> points)
    {
        var proposed = ScadaConfig.Propose(Sample);
        var stations = proposed.Connections.Select((c, i) => (c.Name, Address: 10 + i)).ToDictionary(c => c.Name, c => c.Address, StringComparer.OrdinalIgnoreCase);
        var next = new Dictionary<(int, string), int>();
        var signals = new List<ScadaSignal>();
        points = [];
        foreach (var s in proposed.Signals)
        {
            var address = stations[s.Connection];
            var space = s.Kind == SignalKind.Command ? "c" : s.Kind.IsMeasured() ? "a" : "b";
            var index = next.GetValueOrDefault((address, space));
            next[(address, space)] = index + 1;
            var signal = s with { Connection = "RTU", Station = address, Address = index };
            signals.Add(signal);
            points[signal] = (address, index);
        }
        return proposed with { Connections = [new("RTU", "127.0.0.1", Math.Max(port, 1), 0, FieldProtocol.Dnp3, 1)], Signals = signals };
    }

    private static async Task Until(Func<bool> condition, string what, GridEngine? engine = null, int seconds = 15)
    {
        for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; await Task.Delay(30))
        {
            bool ok;
            try { ok = condition(); } catch (KeyNotFoundException) { ok = false; }
            if (ok) return;
        }
        Assert.Fail($"Not reached: {what}. {(engine is null ? "" : string.Join(" | ", engine.Snapshot.Events.Take(12).Select(e => e.Text)))}");
    }
}

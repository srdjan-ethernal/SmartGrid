using SmartGrid.Core;
using SmartGrid.Scada;

namespace SmartGrid.Tests;

[Collection(RealTime.Name)]
public class Iec61850Tests
{
    private static readonly GridModel Sample = SampleGrid.Create();

    [Fact]
    public void References_become_mms_names()
    {
        Assert.Equal(("IED1LD0", "XCBR1$ST$Pos"), Iec61850Reference.Value("IED1LD0/XCBR1.Pos"));
        Assert.Equal(("IED1LD0", "XCBR1$ST$Pos$stVal"), Iec61850Reference.Value("IED1LD0/XCBR1.Pos.stVal"));
        Assert.Equal(("LD0", "MMXU1$MX$TotW$mag$f"), Iec61850Reference.Value("LD0/MMXU1.TotW.mag.f"));
        Assert.Equal(("LD0", "MMXU1$MX$A$phsA$cVal$mag$f"), Iec61850Reference.Value("LD0/MMXU1.A.phsA.cVal.mag.f"));
        Assert.Equal(("LD0", "GGIO1$ST$Ind1$stVal"), Iec61850Reference.Value("LD0/GGIO1.Ind1.stVal [ST]"));
        Assert.Equal(("LD0", "LLN0$CF$Mod$ctlModel"), Iec61850Reference.Value("LD0/LLN0.Mod.ctlModel [CF]"));
        Assert.Equal(("LD0", "CSWI1$CO$Pos$Oper"), Iec61850Reference.Control("LD0/CSWI1.Pos", "Oper"));
        Assert.Null(Iec61850Reference.Problem("LD0/XCBR1.Pos"));
        Assert.NotNull(Iec61850Reference.Problem("XCBR1.Pos"));
        Assert.NotNull(Iec61850Reference.Problem("LD0/XCBR1"));
        Assert.NotNull(Iec61850Reference.Problem(null));
    }

    [Fact]
    public void Ber_integers_are_the_shortest_form()
    {
        Assert.Equal([0x02, 0x03, 0x00, 0xFD, 0xE8], Ber.Integer(0x02, 65000));
        Assert.Equal([0x02, 0x01, 0xFF], Ber.Integer(0x02, -1));
        Assert.Equal([0x02, 0x01, 0x7F], Ber.Integer(0x02, 127));
        Assert.Equal([0x02, 0x02, 0x00, 0x80], Ber.Integer(0x02, 128));
        Assert.Equal([0x86, 0x02, 0x00, 0xC8], Ber.Unsigned(0x86, 200));
        var big = Ber.Tlv(0x04, new byte[300]);
        Assert.Equal([0x04, 0x82, 0x01, 0x2C], big[..4]);
        Assert.Equal(300, Ber.Read(big).Length);
    }

    [Fact]
    public void Values_carry_position_quality_and_time()
    {
        var at = new DateTime(2026, 12, 18, 20, 15, 30, DateTimeKind.Local);
        var on = MmsData.Parse(Ber.Read(Ber.Tlv(MmsData.Structure, Ber.Tlv(MmsData.BitString, [0x06, 0x80]), Ber.Tlv(MmsData.BitString, [0x03, 0x00, 0x00]),
            Ber.Tlv(MmsData.UtcTime, MmsData.Utc(at))))).Reading()!.Value;
        Assert.Equal((1, true), (on.Value, on.Good));
        Assert.Equal(at, on.DeviceTime!.Value, TimeSpan.FromMilliseconds(1));
        var invalid = MmsData.Parse(Ber.Read(Ber.Tlv(MmsData.Structure, Ber.Tlv(MmsData.BitString, [0x06, 0x40]), Ber.Tlv(MmsData.BitString, [0x03, 0x40, 0x00])))).Reading()!.Value;
        Assert.Equal((0, false), (invalid.Value, invalid.Good));
        Assert.False(MmsData.Parse(Ber.Read(Ber.Tlv(MmsData.BitString, [0x06, 0x00]))).Reading()!.Value.Good);
        Assert.Equal(1.0, MmsData.Parse(Ber.Read(Ber.Tlv(MmsData.Boolean, [0xFF]))).Reading()!.Value.Value);
        Assert.Equal(300, MmsData.Parse(Ber.Read(Ber.Unsigned(MmsData.Unsigned, 300))).Reading()!.Value.Value);
    }

    [Fact]
    public async Task Master_reads_values_and_commands_with_select_before_operate()
    {
        await using var server = new MmsTestServer();
        server.SetPosition("LD0", "XCBR1", closed: true);
        server.SetFloat("LD0", "MMXU1$MX$TotW$mag$f", 123.5f);
        server.SetBoolean("LD0", "PTRC1$ST$Op$general", false);
        Iec61850Point[] points =
        [
            new(1, 1, "LD0/XCBR1.Pos", false, false),
            new(1, 2, "LD0/MMXU1.TotW.mag.f", true, false),
            new(1, 3, "LD0/PTRC1.Op.general", false, false),
            new(1, 4, "LD0/CSWI1.Pos", false, true),
            new(1, 5, "LD0/NEMA1.Pos", false, false),
        ];
        server.Written = (domain, item, data) => item == "CSWI1$CO$Pos$Oper" && data.Children().First().Content[0] == 0 ? null : 3;
        var master = new Iec61850Master("127.0.0.1", server.Port, points);
        var received = new System.Collections.Concurrent.ConcurrentDictionary<int, Reading>();
        var problems = new System.Collections.Concurrent.ConcurrentBag<string>();
        var connected = new TaskCompletionSource();
        master.Received += (p, r) => received[p.Address] = r;
        master.Problem += problems.Add;
        master.StateChanged += (up, _) => { if (up) connected.TrySetResult(); };
        using var stop = new CancellationTokenSource();
        var run = master.RunAsync(stop.Token);
        try
        {
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Until(() => received.Count >= 3, "values");
            Assert.Equal((1, true), (received[1].Value, received[1].Good));
            Assert.Equal(123.5, received[2].Value);
            Assert.Equal(0, received[3].Value);
            Assert.Contains(problems, p => p.Contains("NEMA1", StringComparison.Ordinal));

            var opened = await master.CommandAsync(new CommandPoint(1, 4, true, true), close: false, CancellationToken.None);
            Assert.Equal(CommandOutcome.Accepted, opened.Outcome);
            Assert.Contains(server.Reads, r => r.Item == "CSWI1$CO$Pos$SBO");
            var (_, item, data) = server.Writes.Last();
            Assert.Equal("CSWI1$CO$Pos$Oper", item);
            var oper = MmsData.Parse(Ber.Read(data is [MmsData.Structure, ..] ? data : Ber.Tlv(MmsData.Structure, data)));
            Assert.Equal(false, oper.Items[0].Value);
            Assert.Equal("SmartGrid DMS", System.Text.Encoding.ASCII.GetString((byte[])oper.Items[1].Items[1].Value!));

            var refused = await master.CommandAsync(new CommandPoint(1, 4, true, false), close: true, CancellationToken.None);
            Assert.Equal(CommandOutcome.Rejected, refused.Outcome);
            Assert.Contains("nije dozvoljen", refused.Text);
            Assert.Equal(CommandOutcome.Rejected, (await master.CommandAsync(new CommandPoint(1, 9, true, false), true, CancellationToken.None)).Outcome);
        }
        finally
        {
            await stop.CancelAsync();
            await run;
        }
        var silent = new Iec61850Master("127.0.0.1", server.Port, points, readOnly: true);
        Assert.Equal(CommandOutcome.Rejected, (await silent.CommandAsync(new CommandPoint(1, 4, true, false), true, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Refused_association_is_reported()
    {
        await using var server = new MmsTestServer { RefuseAssociation = true };
        var master = new Iec61850Master("127.0.0.1", server.Port, [new(1, 1, "LD0/XCBR1.Pos", false, false)]);
        var down = new TaskCompletionSource<string?>();
        master.StateChanged += (up, reason) => { if (!up) down.TrySetResult(reason); };
        using var stop = new CancellationTokenSource();
        var run = master.RunAsync(stop.Token);
        var reason = await down.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stop.CancelAsync();
        await run;
        Assert.Contains("asocijacij", reason);
    }

    [Fact]
    public async Task Engine_follows_an_iec61850_device_and_commands_it()
    {
        await using var server = new MmsTestServer();
        var config = Config(server.Port, out var names);
        var (map, problems) = FieldMap.Create(config, Sample, trial: false);
        Assert.DoesNotContain(problems, p => p.Error);
        var normal = Sample.NormalState();
        foreach (var signal in config.Signals)
        {
            var (domain, item) = names[signal];
            if (signal.Kind == SignalKind.Position) server.SetPosition(domain, item, normal[Sample.SwitchById(signal.Element).Index]);
            else if (signal.Kind is SignalKind.Trip or SignalKind.Indicator) server.SetBoolean(domain, item, false);
            else if (signal.Kind.IsMeasured()) server.SetFloat(domain, item, signal.Kind == SignalKind.Voltage ? 10.2f : 50f);
        }
        server.Written = (domain, item, data) =>
        {
            var element = config.Signals.First(s => s.Kind == SignalKind.Command && Iec61850Reference.Control(s.Reference!, "Oper") == (domain, item)).Element;
            var position = config.Signals.First(s => s.Kind == SignalKind.Position && s.Element == element);
            server.SetPosition(names[position].Domain, names[position].Item, data.Children().First().Content[0] != 0);
            return null;
        };
        var engine = new GridEngine(map!.Model, DateTime.Now, live: map.Setup);
        await using var session = new ScadaSession(engine, map);
        using var stop = new CancellationTokenSource();
        var clock = Task.Run(async () => { while (!stop.IsCancellationRequested) { engine.Tick(TimeSpan.Zero, DateTime.Now); await Task.Delay(100); } });
        try
        {
            await Until(() => engine.Snapshot.Live!.Positions.All(p => p != PositionQuality.Unknown), "all positions");
            Assert.True(engine.SetControl(true, "admin").Ok);
            var sw = Sample.SwitchById("Z13/Z16");
            Assert.True(engine.Operate(sw.Index, false, "admin").Ok);
            await Until(() => !engine.Snapshot.IsClosed(sw.Index) && engine.Snapshot.Live!.Pending.Count == 0, "the switch opened");
            Assert.Empty(session.Problems);
        }
        finally
        {
            await stop.CancelAsync();
            await clock;
        }
    }

    /// <summary>The proposed list on one IEC 61850 connection: each switch is a breaker and a control object of its own.</summary>
    private static ScadaConfig Config(int port, out Dictionary<ScadaSignal, (string Domain, string Item)> names)
    {
        var proposed = ScadaConfig.Propose(Sample);
        var numbers = new Dictionary<string, int>();
        int Number(string element) => numbers.TryGetValue(element, out var n) ? n : numbers[element] = numbers.Count + 1;
        var signals = new List<ScadaSignal>();
        names = [];
        var address = 0;
        foreach (var s in proposed.Signals)
        {
            var n = Number(s.Element);
            var reference = s.Kind switch
            {
                SignalKind.Position => $"LD0/XCBR{n}.Pos",
                SignalKind.Command => $"LD0/CSWI{n}.Pos",
                SignalKind.Trip => $"LD0/PTRC{n}.Op.general",
                SignalKind.Indicator => $"LD0/SFPI{n}.Str.general",
                _ => $"LD0/MMXU{n}.{s.Kind}.mag.f",
            };
            var signal = s with { Connection = "IED", Station = 1, Address = ++address, Reference = reference };
            signals.Add(signal);
            names[signal] = s.Kind == SignalKind.Position ? ("LD0", $"XCBR{n}") : Iec61850Reference.Value(reference);
        }
        return proposed with { Connections = [new("IED", "127.0.0.1", port, 0, FieldProtocol.Iec61850)], Signals = signals };
    }

    private static async Task Until(Func<bool> condition, string what, int seconds = 15)
    {
        for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; await Task.Delay(30))
        {
            bool ok;
            try { ok = condition(); } catch (KeyNotFoundException) { ok = false; }
            if (ok) return;
        }
        Assert.Fail($"Nije dočekano: {what}");
    }
}

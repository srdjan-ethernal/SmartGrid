using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Scada;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;
using SmartGrid.Web.Training;

namespace SmartGrid.Tests;

/// <summary>Trial run beside the existing control system: only watching, comparing and counting days.</summary>
public sealed class TrialTests : AppTest
{
    private static readonly GridModel Sample = SampleGrid.Create();
    private static readonly int Remote = Sample.SwitchById("Z13/Z16").Index;
    private static readonly int Manual = Sample.Switches.First(s => s.IsOperable && !s.Remote).Index;

    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();

    // ---- comparison ------------------------------------------------------------------------------

    [Fact]
    public void Positions_are_compared_only_where_both_sides_know_them()
    {
        var closed = Sample.NormalState();
        var quality = Sample.Switches.Select(s => s.Remote ? PositionQuality.Good : PositionQuality.Entered).ToArray();
        var unreliable = Sample.Switches.First(s => s.Remote && s.Index != Remote && s.Index != 0).Index;
        quality[unreliable] = PositionQuality.Unknown;
        var theirs = Sample.Switches.Where(s => s.IsOperable && s.Index != 0).Select(s => new ExternalPosition(s.Id.ToLowerInvariant(), closed[s.Index])).ToList();
        theirs[theirs.FindIndex(p => p.Switch == Sample.Switches[Remote].Id.ToLowerInvariant())] = new(Sample.Switches[Remote].Id, !closed[Remote]);
        theirs[theirs.FindIndex(p => p.Switch == Sample.Switches[Manual].Id.ToLowerInvariant())] = new(Sample.Switches[Manual].Id, !closed[Manual]);
        theirs.Add(new("NEPOZNAT-1", true));

        var result = ShadowCheck.Compare(Sample, closed, quality, theirs);
        Assert.Equal([(Remote, true), (Manual, false)], result.Mismatches.OrderBy(m => !m.Telemetered).Select(m => (m.Switch, m.Telemetered)));
        Assert.Equal([Sample.Switches[unreliable].Id], result.Unreliable);
        Assert.Equal("NEPOZNAT-1", Assert.Single(result.Unknown).Switch);
        Assert.Equal(Sample.Switches[0].IsOperable ? 1 : 0, result.Missing);
        Assert.Equal(theirs.Count - 2, result.Compared);
    }

    private static LiveStatus Live(GridModel model, Action<double?[], double?[], double?[]> measure)
    {
        var (amps, kw, kv) = (new double?[model.Branches.Count], new double?[model.Feeders.Count], new double?[model.Buses.Count]);
        measure(amps, kw, kv);
        return new LiveStatus(false, false, new PositionQuality[model.Switches.Count], [], [], amps, kw, kv, [], new Dictionary<int, string>());
    }

    [Fact]
    public void Measurements_that_the_positions_cannot_explain_are_found()
    {
        var closed = Sample.NormalState();
        var head = Sample.Switches[Sample.Feeders[0].HeadSwitch];
        closed[head.Index] = false;
        var topology = Topology.Trace(Sample, closed);
        var dead = Sample.Branches.First(b => b.Index != head.Branch && !topology.IsLive(Sample.BranchNode(b.Index)));
        var live = Sample.Branches.First(b => topology.IsLive(Sample.BranchNode(b.Index)));
        var bus = Sample.Substations[0].Bus;

        Assert.Empty(ShadowCheck.Measurements(Sample, topology, Live(Sample, (a, p, u) =>
        {
            (a[dead.Index], a[live.Index], u[bus]) = (ShadowCheck.NoiseAmps - 1, 120, Sample.Kv(bus));
        })));
        var found = ShadowCheck.Measurements(Sample, topology, Live(Sample, (a, p, u) =>
        {
            (a[dead.Index], p[Sample.Feeders[0].Index], u[bus]) = (40, 900, 0.2);
        }));
        Assert.Equal([$"I:{dead.Id}", $"P:{Sample.Feeders[0].Id}", $"U:{Sample.Buses[bus].Id}"], found.Select(f => f.Key));
        Assert.Contains("40 A", found[0].Text);
    }

    // ---- the export of the existing system --------------------------------------------------------

    [Fact]
    public void Export_of_the_existing_system_is_read_from_csv_with_its_own_habits()
    {
        var csv = "﻿Oznaka;Stanje;Vreme\r\n\"Z13/Z16\";Uključen;15.12.2026 10:05:00\r\nI13/I14;0;15.12.2026 10:06:30\r\n\r\nK-1;OPEN;\r\nk-1;otvoren;\r\n";
        var (state, messages) = ExternalStateFile.Read(new MemoryStream(Encoding.UTF8.GetBytes(csv)), "stanje.csv");
        Assert.DoesNotContain(messages, m => m.Level == MessageLevel.Error);
        Assert.Equal([("Z13/Z16", true), ("I13/I14", false), ("K-1", false)], state!.Positions.Select(p => (p.Switch, p.Closed)));
        Assert.Equal(new DateTime(2026, 12, 15, 10, 6, 30), state.Time);

        var comma = ExternalStateFile.Read(new MemoryStream(Encoding.UTF8.GetBytes("Oznaka,Stanje\nA,1\n")), "x.txt");
        Assert.True(comma.State!.Positions.Single().Closed);
        Assert.Null(comma.State.Time);
        Assert.Contains(comma.Messages, m => m.Level == MessageLevel.Warning && m.Text.Contains("trenutnim"));
    }

    [Theory]
    [InlineData("Aparat;Stanje\nA;1\n", "Nedostaje kolona „Oznaka“")]
    [InlineData("Oznaka;Stanje\nA;možda\n", "nije dozvoljeno")]
    [InlineData("Oznaka;Stanje\nA;1\na;0\n", "sa drugim stanjem")]
    [InlineData("Oznaka;Stanje;Vreme\nA;1;juče\n", "nije vreme")]
    [InlineData("Oznaka;Stanje\n;1\n", "Oznaka: nedostaje")]
    [InlineData("Oznaka;Stanje\n", "ne sadrži nijedan")]
    public void Mistakes_in_the_export_are_shown_with_their_row(string csv, string expected)
    {
        var (state, messages) = ExternalStateFile.Read(new MemoryStream(Encoding.UTF8.GetBytes(csv)), "stanje.csv");
        Assert.Null(state);
        Assert.Contains(messages, m => m.Level == MessageLevel.Error && m.Text.Contains(expected));
    }

    [Fact]
    public void Example_of_the_format_reads_back_from_excel()
    {
        var closed = Sample.NormalState();
        var at = new DateTime(2026, 12, 15, 9, 30, 0);
        var (state, messages) = ExternalStateFile.Read(new MemoryStream(ExternalStateFile.Export(Sample, closed, at)), "stanje.xlsx");
        Assert.DoesNotContain(messages, m => m.Level == MessageLevel.Error);
        Assert.Equal(at, state!.Time);
        Assert.Empty(ShadowCheck.Compare(Sample, closed, null, state.Positions).Mismatches);
        Assert.Equal(Sample.Switches.Count(s => s.IsOperable), state.Positions.Count);
    }

    // ---- counting the days -----------------------------------------------------------------------

    [Fact]
    public void Clean_days_count_only_whole_compared_days_after_the_last_fault_of_this_system()
    {
        var start = new DateTime(2027, 3, 1, 8, 0, 0, DateTimeKind.Local).ToUniversalTime();
        DateTime Day(int d, int hour = 10) => new DateTime(2027, 3, d, hour, 0, 0, DateTimeKind.Local).ToUniversalTime();
        var run = new TrialRunRow { StartedAt = start, Days = 3 };
        List<TrialComparisonRow> comparisons = [.. new[] { 2, 3, 5, 6, 7 }.Select(d => new TrialComparisonRow { At = Day(d) })];

        var p = TrialDesk.Progress(run, [], comparisons, Day(8));
        Assert.Equal((5, 1, true), (p.CleanDays, p.Gaps.Count, p.Met));
        Assert.Equal(new DateOnly(2027, 3, 4), p.Gaps[0]);

        // The existing system was wrong: the count goes on.
        List<TrialFindingRow> findings = [new() { FoundAt = Day(5), Cause = FindingCause.ExistingSystem, ResolvedAt = Day(5, 12) }];
        Assert.Equal(5, TrialDesk.Progress(run, findings, comparisons, Day(8)).CleanDays);
        // A wrong signal starts the count anew from when it was fixed.
        findings.Add(new() { FoundAt = Day(5), Cause = FindingCause.Signals, ResolvedAt = Day(5, 14) });
        p = TrialDesk.Progress(run, findings, comparisons, Day(8));
        Assert.Equal((2, false), (p.CleanDays, p.Met));
        // Something not explained yet stops everything.
        findings.Add(new() { FoundAt = Day(7) });
        p = TrialDesk.Progress(run, findings, comparisons, Day(8));
        Assert.Equal((0, 1, false), (p.CleanDays, p.Open, p.Met));
    }

    // ---- in the real application, with equipment ---------------------------------------------------

    private static (FieldSimulator Field, ScadaConfig Config) Equipment()
    {
        var config = ScadaConfig.Propose(Sample);
        var field = new FieldSimulator(FieldMap.Create(config, Sample, trial: true).Map!, Sample.NormalState());
        return (field, config with { Connections = [.. config.Connections.Select((c, i) => c with { Host = "127.0.0.1", Port = field.Ports[i] })] });
    }

    private static async Task<GridSnapshot> UntilAsync(GridHost host, Func<GridSnapshot, bool> condition, string what)
    {
        for (var i = 0; i < 400; i++, await Task.Delay(50))
            if (host.Current.Snapshot is var s && condition(s)) return s;
        Assert.Fail($"Not reached: {what}");
        return null!;
    }

    private static bool Complete(GridSnapshot s) => s.Live is { Links.Count: > 0 } live && live.Links.All(l => l.Connected) && live.Positions.All(p => p != PositionQuality.Unknown);

    private async Task<(WebApplicationFactory<Program> App, FieldSimulator Field, AccessGuard Admin)> LiveAsync(bool readOnly)
    {
        var (field, config) = Equipment();
        var app = Start(configure: b => b.UseSetting("Scada:ReadOnly", readOnly ? "true" : "false"));
        var admin = await WebTests.SignInAsync(app, "admin", Roles.Administrator);
        var scada = new ScadaAdministration(admin, Get<GridHost>(app), Get<GridStore>(app), Get<GridHandover>(app), Get<ScadaService>(app), Get<IDbContextFactory<DmsDb>>(app));
        Assert.True((await scada.ImportAsync(config, "signali.xlsx")).Ok);
        Assert.True((await scada.SetModeAsync(OperatingMode.Live)).Ok);
        await UntilAsync(Get<GridHost>(app), Complete, "positions");
        return (app, field, admin);
    }

    [Fact]
    public async Task Whoever_is_on_duty_over_real_equipment_does_not_exercise()
    {
        var (app, field, admin) = await LiveAsync(readOnly: true);
        await using var _ = field;
        var ana = ActivatorUtilities.CreateInstance<TrainingDesk>(app.Services, await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        Assert.True((await ActivatorUtilities.CreateInstance<TrainingDesk>(app.Services, admin).ProposeAsync()).Ok);
        await using (var db = OpenDatabase())
        {
            db.Duties.Add(new() { UserName = "ana", DisplayName = "Ana", From = GridStore.Now });
            await db.SaveChangesAsync();
        }
        Get<DutyRoster>(app).Refresh();
        Assert.Contains("U smeni si", (await ana.ChooseAsync(1)).Refusal);

        await using (var db = OpenDatabase()) await db.Duties.ExecuteUpdateAsync(u => u.SetProperty(d => d.To, GridStore.Now));
        Get<DutyRoster>(app).Refresh();
        var (id, refusal) = await ana.ChooseAsync(1);
        Assert.Null(refusal);
        // The network is live, but the exercise has an engine that has never heard of the equipment.
        var seat = (await ana.SeatAsync(id!.Value))!;
        Assert.False(seat.Engine.IsLive);
        Assert.True((await seat.OperateAsync((e, user) => e.Operate(Remote, !e.Snapshot.Closed[Remote], user))).Ok);
        await Task.Delay(300);
        Assert.Empty(field.Log);
    }

    [Fact]
    public async Task Server_set_up_for_watching_only_never_operates_the_equipment()
    {
        var (app, field, _) = await LiveAsync(readOnly: true);
        await using var _ = field;
        var engine = Get<GridHost>(app).Current;
        Assert.True(engine.Snapshot.Live!.ReadOnly);
        var refused = engine.SetControl(true, "admin");
        Assert.Equal((false, GridEngine.ReadOnlyRefusal), (refused.Ok, refused.Message));
        Assert.False(engine.Operate(Remote, false, "admin").Ok);
        Assert.False(engine.Snapshot.Live.ControlEnabled);

        // Not even a lower layer that is asked directly sends anything.
        var map = FieldMap.Create(ScadaConfig.Propose(Sample), Sample, trial: true, readOnly: true).Map!;
        await using var simulated = new FieldSimulator(map, Sample.NormalState());
        var master = new Iec104Master("127.0.0.1", simulated.Ports[0], [1], readOnly: true);
        var reply = await master.CommandAsync(map.Commands[Remote].Point, false, default);
        Assert.Equal(CommandOutcome.Rejected, reply.Outcome);
        await Task.Delay(300);
        Assert.Empty(field.Log);
        Assert.Empty(simulated.Log);
    }

    [Fact]
    public async Task Trial_run_compares_positions_takes_hand_kept_ones_and_records_what_disagrees()
    {
        var (app, field, admin) = await LiveAsync(readOnly: true);
        await using var _ = field;
        var host = Get<GridHost>(app);
        var desk = new TrialDesk(admin, host, Get<IDbContextFactory<DmsDb>>(app), Get<GridStore>(app));
        Assert.False((await desk.CompareAsync(new([], null), "x.csv", true)).Ok);
        Assert.True((await desk.StartAsync(30, "zapisnik 1/2027")).Ok);
        Assert.False((await desk.StartAsync(30, "")).Ok);

        // The existing system says: the remote switch is open (a wrong signal here), the manual one too, and knows one more.
        var closed = host.Current.Snapshot.Closed;
        List<ExternalPosition> theirs = [.. Sample.Switches.Where(s => s.IsOperable).Select(s => new ExternalPosition(s.Id,
            s.Index == Remote || s.Index == Manual ? !closed[s.Index] : closed[s.Index]))];
        theirs.Add(new("TS-99/K1", true));
        var result = await desk.CompareAsync(new(theirs, DateTime.Now.AddMinutes(-1)), "stanje.csv", adopt: true);
        Assert.False(result.Ok);
        Assert.Contains("ručnim aparatima preuzet položaj iz postojećeg sistema: 1", result.Message);
        Assert.Equal(!closed[Manual], host.Current.Snapshot.Closed[Manual]);

        var view = await desk.ViewAsync();
        Assert.Equal([(FindingKind.Model, "TS-99/K1"), (FindingKind.Position, "Z13/Z16")], view.Findings.Select(f => (f.Kind, f.Element)).OrderBy(f => f.Element));
        var comparison = Assert.Single(view.Comparisons);
        Assert.Equal((1, 1, 0), (comparison.Mismatched, comparison.Adopted, comparison.Missing));

        // The same disagreement again is seen again, not recorded twice.
        await desk.CompareAsync(new(theirs, DateTime.Now), "stanje2.csv", adopt: true);
        view = await desk.ViewAsync();
        Assert.Equal(2, view.Findings.Count);
        Assert.Equal(2, view.Findings.Single(f => f.Element == "Z13/Z16").Seen);

        // A switch that moved after the export is no disagreement.
        var exported = DateTime.Now;
        await Task.Delay(1100);
        field.MoveLocally(Remote, !closed[Remote]);
        await UntilAsync(host, s => s.Closed[Remote] != closed[Remote], "moved");
        for (var i = 0; i < 100; i++, await Task.Delay(50))
        {
            await using var db = OpenDatabase();
            if (await db.Events.AnyAsync(e => e.Source == "Oprema" && e.Text.StartsWith("Z13/Z16 "))) break;
        }
        List<ExternalPosition> old = [.. theirs.Where(p => p.Switch != "TS-99/K1").Select(p => p.Switch == "Z13/Z16" ? p with { Closed = closed[Remote] } : p)];
        var later = await desk.CompareAsync(new(old, exported), "stanje3.csv", adopt: true);
        Assert.True(later.Ok, later.Message);
        Assert.Contains("promenjeno posle izvoza: 1", later.Message);

        // Explained.
        var finding = (await desk.ViewAsync()).Findings.Single(f => f.Element == "Z13/Z16");
        Assert.False((await desk.ExplainAsync(finding.Id, FindingCause.Signals, " ")).Ok);
        Assert.True((await desk.ExplainAsync(finding.Id, FindingCause.Signals, "Obrnut signal u spisku, ispravljeno")).Ok);
        view = await desk.ViewAsync();
        Assert.Equal(1, view.Progress!.Open);

        var report = await desk.ReportAsync();
        Assert.NotNull(report);
        Assert.True((await desk.EndAsync("Prekinuto radi probe")).Ok);
        Assert.Null((await desk.ViewAsync()).Run);
    }

    [Fact]
    public async Task Measurement_that_disagrees_with_the_positions_twice_in_a_row_is_recorded()
    {
        var (app, field, admin) = await LiveAsync(readOnly: true);
        await using var _ = field;
        var host = Get<GridHost>(app);
        var desk = new TrialDesk(admin, host, Get<IDbContextFactory<DmsDb>>(app), Get<GridStore>(app));
        Assert.True((await desk.StartAsync(10, "")).Ok);
        var watch = new TrialWatch(host, Get<IDbContextFactory<DmsDb>>(app), NullLogger<TrialWatch>.Instance);

        var head = Sample.Feeders[0].HeadSwitch;
        field.MoveLocally(head, false);
        var s = await UntilAsync(host, x => !x.Closed[head], "feeder opened");
        var dead = Sample.Branches.First(b => b.Index != Sample.Switches[head].Branch && !s.Topology.IsLive(Sample.BranchNode(b.Index)));
        void Measure() => host.Current.Receive([new FieldValue(SignalKind.Current, dead.Index, 60, true)]);

        Measure();
        await UntilAsync(host, x => x.Live!.CurrentA[dead.Index] == 60, "measured");
        await watch.CheckAsync(default);
        Assert.Empty((await desk.ViewAsync()).Findings);
        Measure();
        await watch.CheckAsync(default);
        var finding = Assert.Single((await desk.ViewAsync()).Findings);
        Assert.Equal((FindingKind.Measurement, dead.Id), (finding.Kind, finding.Element));
        Assert.Contains(host.Current.Snapshot.Events, e => e.Source == TrialDesk.Source && e.Text.Contains(dead.Id));
    }
}

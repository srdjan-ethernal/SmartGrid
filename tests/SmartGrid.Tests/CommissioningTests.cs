using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Scada;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Bringing the equipment under control step by step: trial run, tests with a crew, acceptance.</summary>
public sealed class CommissioningTests : AppTest
{
    private static readonly GridModel Sample = SampleGrid.Create();
    private static readonly DateTime Evening = new(2026, 1, 15, 17, 0, 0);
    private static readonly FieldMap Map = FieldMap.Create(ScadaConfig.Propose(Sample), Sample, trial: true, gated: true).Map!;
    private static int Sw(string id) => Sample.SwitchById(id).Index;

    private static (GridEngine Engine, List<PendingCommand> Sent) Start()
    {
        var engine = new GridEngine(Map.Model, Evening, live: Map.Setup);
        var sent = new List<PendingCommand>();
        engine.CommandIssued += sent.Add;
        var values = new List<FieldValue>();
        foreach (var s in Sample.Switches)
        {
            if (Map.Setup.Telemetered[s.Index]) values.Add(new(SignalKind.Position, s.Index, s.NormallyClosed ? 1 : 0, true));
            if (Map.Setup.Trip[s.Index]) values.Add(new(SignalKind.Trip, s.Index, 0, true));
            if (Map.Setup.Indicator[s.Index]) values.Add(new(SignalKind.Indicator, s.Index, 0, true));
        }
        engine.Receive(values);
        return (engine, sent);
    }

    private static Rollout Allowed(params int[] commissioned)
    {
        var flags = new bool[Sample.Switches.Count];
        foreach (var sw in commissioned) flags[sw] = true;
        return new Rollout(null, flags, "nije primljena");
    }

    [Fact]
    public void Nothing_is_allowed_until_the_server_says_what_is()
    {
        var (engine, sent) = Start();
        Assert.Equal((false, Rollout.Checking), (engine.SetControl(true, "ana").Ok, engine.SetControl(true, "ana").Message));

        engine.SetRollout(Allowed() with { ControlRefusal = "Nema probnog rada." });
        Assert.Equal("Nema probnog rada.", engine.SetControl(true, "ana").Message);

        engine.SetRollout(Allowed());
        Assert.True(engine.SetControl(true, "ana").Ok);
        Assert.Equal("nije primljena", engine.SetAutoFlisr(true, "ana").Message);
        // Not commissioned: a crew goes, although the switch could take a command.
        var remote = Sw("Z13/Z16");
        Assert.True(engine.Operate(remote, false, "ana").Ok);
        Assert.Empty(sent);
        Assert.Equal(remote, Assert.Single(engine.Snapshot.CrewJobs).Switch);

        engine.SetRollout(Allowed(Sw("I13/I14")) with { AutomaticRefusal = null });
        Assert.True(engine.Operate(Sw("I13/I14"), false, "ana").Ok);
        Assert.Equal(Sw("I13/I14"), Assert.Single(sent).Switch);
        Assert.True(engine.SetAutoFlisr(true, "ana").Ok);

        // Taking the permission back stops what depended on it.
        engine.SetRollout(Allowed() with { ControlRefusal = "Probni rad poništen." });
        Assert.False(engine.Snapshot.Live!.ControlEnabled);
        Assert.False(engine.Snapshot.AutoFlisr);
    }

    [Fact]
    public void Plan_sends_crews_to_switches_that_are_not_commissioned()
    {
        var (engine, sent) = Start();
        engine.SetRollout(Allowed());
        engine.SetControl(true, "ana");
        var (manual, remote) = (Sw("Z12/Z11"), Sw("Z17/I17"));
        Assert.True(engine.EnterPosition(manual, false, "ana").Ok);
        engine.Receive([new(SignalKind.Position, remote, 1, true)]);

        Assert.True(engine.RequestPlan(PlanKind.ReturnToNormal, "ana").Ok);
        Assert.True(engine.ApprovePlan(engine.Snapshot.Plan!.Id, "ana").Ok);
        engine.Tick(TimeSpan.FromSeconds(1));
        Assert.Empty(sent);
        Assert.NotEmpty(engine.Snapshot.CrewJobs);
        Assert.Equal(PlanStatus.Executing, engine.Snapshot.Plan.Status);

        // Commissioning a switch meanwhile does not disturb the plan: its next steps simply take commands.
        engine.SetRollout(Allowed(remote));
        Assert.Equal(PlanStatus.Executing, engine.Snapshot.Plan.Status);
    }

    [Fact]
    public void Executing_plan_stops_when_its_switch_is_no_longer_commissioned()
    {
        var (engine, _) = Start();
        var (manual, remote) = (Sw("Z12/Z11"), Sw("Z17/I17"));
        engine.SetRollout(Allowed(remote));
        engine.SetControl(true, "ana");
        engine.EnterPosition(manual, false, "ana");
        engine.Receive([new(SignalKind.Position, remote, 1, true)]);
        engine.RequestPlan(PlanKind.ReturnToNormal, "ana");
        engine.ApprovePlan(engine.Snapshot.Plan!.Id, "ana");
        engine.Tick(TimeSpan.FromSeconds(1));

        engine.SetRollout(Allowed());
        Assert.Equal(PlanStatus.Aborted, engine.Snapshot.Plan.Status);
        Assert.Contains(engine.Snapshot.Events, e => e.Text.Contains("više nije pušten u rad"));
    }

    [Fact]
    public void Test_command_goes_only_with_a_crew_and_reports_what_the_equipment_did()
    {
        var (engine, sent) = Start();
        engine.SetRollout(Allowed());
        var sw = Sw("Z13/Z16");
        Assert.Equal("Upravljanje opremom je isključeno", engine.TestCommand(sw, false, "ana", "Ekipa 1").Message);
        engine.SetControl(true, "ana");
        Assert.False(engine.TestCommand(sw, false, "ana", " ").Ok);
        Assert.False(engine.TestCommand(sw, true, "ana", "Ekipa 1").Ok); // already closed
        Assert.False(engine.TestCommand(Sw("Z12/Z11"), false, "ana", "Ekipa 1").Ok); // no command at all

        Assert.True(engine.TestCommand(sw, false, "ana", "Ekipa 1").Ok);
        Assert.Equal(sw, Assert.Single(sent).Switch);
        Assert.Equal(CommissioningOutcome.Sent, engine.Snapshot.Live!.Tests[sw].Outcome);
        Assert.False(engine.TestCommand(sw, false, "ana", "Ekipa 1").Ok);
        engine.Receive([new(SignalKind.Position, sw, 0, true)]);
        var test = engine.Snapshot.Live!.Tests[sw];
        Assert.Equal((CommissioningOutcome.Confirmed, "Ekipa 1", false), (test.Outcome, test.Crew, test.Close));

        engine.ForgetTest(sw);
        Assert.True(engine.TestCommand(sw, true, "ana", "Ekipa 1").Ok);
        engine.Tick(TimeSpan.FromSeconds(Map.Setup.CommandTimeout.TotalSeconds + 1));
        test = engine.Snapshot.Live!.Tests[sw];
        Assert.Equal(CommissioningOutcome.Failed, test.Outcome);
        Assert.Contains("položaj", test.Reason);
    }

    [Fact]
    public void Test_of_a_switch_holds_only_while_its_wiring_is_the_same()
    {
        var sw = Sw("Z13/Z16");
        var wiring = Map.Wiring(sw);
        Assert.Contains("komanda", wiring);
        Assert.Contains("položaj", wiring);
        List<CommissioningRow> rows =
        [
            new() { Id = 1, Switch = "z13/z16", Close = false, Passed = true, Wiring = wiring },
            new() { Id = 2, Switch = "Z13/Z16", Close = true, Passed = true, Wiring = wiring },
        ];
        Assert.True(RolloutRules.Switches(Map, rows).Single(s => s.Switch == sw).Commissioned);

        var moved = Map.Config with { Signals = [.. Map.Config.Signals.Select(s => s.Element == "Z13/Z16" && s.Kind == SignalKind.Position ? s with { Inverted = !s.Inverted } : s)] };
        var other = FieldMap.Create(moved, Sample, trial: true, gated: true).Map!;
        Assert.False(RolloutRules.Switches(other, rows).Single(s => s.Switch == sw).Commissioned);

        rows.Add(new() { Id = 3, Kind = CommissioningKind.Revoked, Switch = "Z13/Z16" });
        Assert.False(RolloutRules.Switches(Map, rows).Single(s => s.Switch == sw).Commissioned);
        rows.AddRange([new() { Id = 4, Switch = "Z13/Z16", Passed = true, Wiring = wiring }, new() { Id = 5, Switch = "Z13/Z16", Close = true, Passed = true, Wiring = wiring }]);
        Assert.True(RolloutRules.Switches(Map, rows).Single(s => s.Switch == sw).Commissioned);
        rows.Add(new() { Id = 6, Switch = "Z13/Z16", Close = true, Passed = false, Note = "nije se pomerio" });
        var s = RolloutRules.Switches(Map, rows).Single(s => s.Switch == sw);
        Assert.Equal((false, 6), (s.Commissioned, s.LastFailure!.Id));
    }

    // ---- in the application ---------------------------------------------------------------------

    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();

    private static async Task<GridSnapshot> UntilAsync(GridHost host, Func<GridSnapshot, bool> condition, string what)
    {
        for (var i = 0; i < 400; i++, await Task.Delay(50))
            if (host.Current.Snapshot is var s && condition(s)) return s;
        Assert.Fail($"Not reached: {what}");
        return null!;
    }

    [Fact]
    public async Task Region_is_brought_under_control_step_by_step_and_accepted()
    {
        var app = Start(configure: b => b.UseSetting("Scada:Rollout", "Always"));
        var admin = await WebTests.SignInAsync(app, "admin", Roles.Administrator);
        var (host, store, factory) = (Get<GridHost>(app), Get<GridStore>(app), Get<IDbContextFactory<DmsDb>>(app));
        var scada = new ScadaAdministration(admin, host, store, Get<GridHandover>(app), Get<ScadaService>(app), factory);
        Assert.True((await scada.SetModeAsync(OperatingMode.Trial)).Ok);
        await UntilAsync(host, s => s.Live is { } live && live.Positions.All(p => p != PositionQuality.Unknown), "positions");
        Assert.Equal(RolloutRules.NoTrial, host.Current.SetControl(true, "admin").Message);

        // A trial run that did not meet its condition is not enough.
        var trial = new TrialDesk(admin, host, factory, store);
        Assert.True((await trial.StartAsync(5, "")).Ok);
        Assert.Contains("nije ispunjen", (await trial.EndAsync("Prekinuto")).Message);
        Assert.Contains("nije ispunio uslov", host.Current.SetControl(true, "admin").Message);
        await using (var db = OpenDatabase())
        {
            db.TrialRuns.Add(new TrialRunRow
            {
                Mode = OperatingMode.Trial, Days = 30, StartedAt = DateTime.UtcNow.AddDays(-31), EndedAt = DateTime.UtcNow, Met = true, Outcome = "Uslov ispunjen",
            });
            await db.SaveChangesAsync();
        }
        store.ApplyRollout(host.World);
        Assert.True(host.Current.SetControl(true, "admin").Ok);

        // One switch, tested in both directions with a crew.
        var desk = new CommissioningDesk(admin, host, store, factory);
        var sw = Sw("Z13/Z16");
        Assert.False((await desk.TestAsync(sw, false, "")).Ok);
        Assert.True((await desk.TestAsync(sw, false, "Ekipa 2")).Ok, "test sent");
        await UntilAsync(host, s => s.Live!.Tests.GetValueOrDefault(sw)?.Outcome == CommissioningOutcome.Confirmed, "opened");
        Assert.False((await desk.RecordAsync(sw, false, "")).Ok);
        var first = await desk.RecordAsync(sw, true, "");
        Assert.True(first.Ok, first.Message);
        Assert.True((await desk.TestAsync(sw, true, "Ekipa 2")).Ok);
        await UntilAsync(host, s => s.Live!.Tests.GetValueOrDefault(sw)?.Outcome == CommissioningOutcome.Confirmed, "closed");
        var second = await desk.RecordAsync(sw, true, "uredno");
        Assert.True(second.Ok, second.Message);
        Assert.Contains("pušten u rad", second.Message);
        Assert.True(host.Current.Snapshot.Live!.Rollout!.Commissioned[sw]);
        var view = await desk.ViewAsync();
        Assert.Equal(1, view.Commissioned);
        Assert.Contains("nisu pušteni u rad svi", (await desk.AcceptAsync("zapisnik 1")).Message, StringComparison.OrdinalIgnoreCase);

        // The others were tested too, in this test straight in the records.
        await using (var db = OpenDatabase())
        {
            var map = host.World.Map!;
            foreach (var other in view.Switches.Where(s => !s.Commissioned))
                db.Commissioning.AddRange(
                    new CommissioningRow { Mode = OperatingMode.Trial, Switch = other.Id, Close = false, Passed = true, Wiring = map.Wiring(other.Switch), At = DateTime.UtcNow, Crew = "Ekipa 2" },
                    new CommissioningRow { Mode = OperatingMode.Trial, Switch = other.Id, Close = true, Passed = true, Wiring = map.Wiring(other.Switch), At = DateTime.UtcNow, Crew = "Ekipa 2" });
            await db.SaveChangesAsync();
        }
        Assert.Contains(RolloutRules.NoAcceptance, host.Current.SetAutoFlisr(true, "admin").Message);
        var accepted = await desk.AcceptAsync("zapisnik 1");
        Assert.True(accepted.Ok, accepted.Message);
        Assert.True(host.Current.SetAutoFlisr(true, "admin").Ok);

        await using (var db = OpenDatabase())
        {
            var summary = await RolloutRules.SummaryAsync(db, host.World, default);
            Assert.NotNull(summary!.AcceptedAt);
            Assert.Equal(summary.Commandable, summary.Commissioned);
        }
        Assert.NotNull(await desk.ReportAsync());

        // Work on a switch sends it back to testing, and the region stays accepted.
        Assert.True((await desk.RevokeAsync(sw, "zamenjen pogon")).Ok);
        Assert.False(host.Current.Snapshot.Live!.Rollout!.Commissioned[sw]);
        Assert.True(host.Current.Snapshot.AutoFlisr);
        Assert.True((await desk.WithdrawAsync("ponovna provera")).Ok);
        Assert.False(host.Current.Snapshot.AutoFlisr);

        // After a restart the records still decide.
        var restarted = Get<GridStore>(app).Load();
        Get<GridStore>(app).ApplyRollout(restarted);
        Assert.False(restarted.Engine.Snapshot.Live!.Rollout!.Commissioned[sw]);
        Assert.Null(restarted.Engine.Snapshot.Live.Rollout.ControlRefusal);
    }

    [Fact]
    public async Task Simulator_trial_is_not_gated_unless_asked_for()
    {
        var app = Start(configure: b => b.UseSetting("Scada:Rollout", "Equipment"));
        var admin = await WebTests.SignInAsync(app, "admin", Roles.Administrator);
        var (host, store, factory) = (Get<GridHost>(app), Get<GridStore>(app), Get<IDbContextFactory<DmsDb>>(app));
        var scada = new ScadaAdministration(admin, host, store, Get<GridHandover>(app), Get<ScadaService>(app), factory);
        Assert.True((await scada.SetModeAsync(OperatingMode.Trial)).Ok);
        Assert.Null(host.Current.Snapshot.Live!.Rollout);
        Assert.False((await new CommissioningDesk(admin, host, store, factory).ViewAsync()).Gated);
    }
}

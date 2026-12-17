using System.Text.Json;
using ClosedXML.Excel;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Scada;

namespace SmartGrid.Tests;

/// <summary>Short circuits and whether the protection still sees them after the network has been switched.</summary>
public class ProtectionTests
{
    private static readonly DateTime Evening = new(2026, 1, 14, 18, 0, 0);
    private static readonly GridModel Rural = SampleGrid.CreateWithProtection();

    private static int Switch(GridModel model, string id) => model.SwitchById(id).Index;
    private static GridModel With(GridModel model, string breaker, Func<Protection, Protection> change) =>
        model.WithProtections([.. model.Protections.Select(p => p.Switch == Switch(model, breaker) ? change(p) : p)]);
    private static IEnumerable<Alarm> Alarms(GridEngine engine, string key) => engine.Snapshot.Alarms.Where(a => a.Active && a.Key == key);

    private static ImportResult Import(GridModel model, Action<XLWorkbook>? edit = null)
    {
        using var book = new XLWorkbook(new MemoryStream(ExcelNetwork.Export(model)));
        edit?.Invoke(book);
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        stream.Position = 0;
        return ExcelNetwork.Import(stream, "x");
    }

    // ---- currents ----------------------------------------------------------------------------

    /// <summary>10 kV, the network above 1 Ω, the transformer 1 Ω, then 5 km of line with 1.5 + j2 Ω.</summary>
    private static GridModel Line(double pickup = 300, double time = 0.5, double? high = null, double highTime = 0, double? breaking = null, double shortTime = 0)
    {
        var line = new CableType("line", 0.3, 0.4, 300, shortTime);
        var model = new GridBuilder(10).Source("S", "S", 0, 0, 10, 10, supplyMva: 100).Station("A", "A", 0, 0, 1000, 10, LoadProfile.Residential)
            .Feeder("F", "S", "A", 5, line).Build();
        return model.WithProtections([new(0, pickup, time, high, highTime, breaking)]);
    }

    private static BreakerCheck Only(GridModel model) => Assert.Single(new GridEngine(model, Evening, warmUp: false).StudyProtection(normal: true));

    [Fact]
    public void Currents_are_those_calculated_by_hand()
    {
        var engine = new GridEngine(Line(), Evening, warmUp: false);
        var check = Assert.Single(engine.StudyProtection(normal: true));
        Assert.Equal(1.1 * 10_000 / (Math.Sqrt(3) * 2), check.MaxA, 1); // on the busbar
        Assert.Equal(10_000 / (2 * Math.Sqrt(1.92 * 1.92 + 16)), check.MinA, 1); // at the end, the line is warm
        Assert.Equal("A", check.MinAt);
        var point = Assert.Single(engine.FaultPoints(0, normal: true));
        Assert.Equal(1.1 * 10_000 / (Math.Sqrt(3) * Math.Sqrt(1.5 * 1.5 + 16)), point.MaxA, 1);
        Assert.Equal((0.5, 0.5), (point.TripAtMax, point.TripAtMin));
        Assert.Equal(1000 / 0.95 / (Math.Sqrt(3) * 10), check.LoadA / DemandShare(), 1);
        static double DemandShare() => Enumerable.Range(0, 97).Max(i => Demand.Factor(LoadProfile.Residential, Evening.AddMinutes(15 * i)));
    }

    [Fact]
    public void The_network_above_counts_with_its_loops_and_parallel_transformers()
    {
        // 1000 MVA is 0.1 in per unit of 100 MVA, and each transformer of 20 MVA and 10 % is 0.5.
        static double Busbar(bool coupled)
        {
            var mv = Line();
            var supply = new SupplyBuilder().Bus("H", "TS", 110).Bus("L1", "TS", 35).Bus("L2", "TS", 35).Infeed("EMS", "H", 1000)
                .Transformer("T1", "H", "L1", 20, 10).Transformer("T2", "H", "L2", 20, 10).Coupler("SP", "L1", "L2", closed: coupled).Substation("S-VN", 0, "L1").Build();
            var model = new GridModel { NominalKv = 10, Buses = mv.Buses, Branches = mv.Branches, Switches = mv.Switches, Substations = mv.Substations, Feeders = mv.Feeders, Supply = supply };
            return Only(model).MaxA;
        }
        Assert.Equal(1.1 * 10_000 / (Math.Sqrt(3) * (0.6 + 1)), Busbar(false), 0);
        Assert.Equal(1.1 * 10_000 / (Math.Sqrt(3) * (0.35 + 1)), Busbar(true), 0); // the coupler itself is almost nothing
    }

    // ---- one breaker -------------------------------------------------------------------------

    [Fact]
    public void Every_weakness_is_named()
    {
        static ProtectionIssueKind[] Issues(GridModel model) => [.. Only(model).Issues.Select(i => i.Kind)];
        // Between 1127 A at the end and 3175 A at the beginning, with 60 A of load.
        Assert.Empty(Issues(Line()));
        Assert.Equal([ProtectionIssueKind.Blind], Issues(Line(pickup: 1200)));
        Assert.Equal([ProtectionIssueKind.Weak], Issues(Line(pickup: 900)));
        Assert.Equal([ProtectionIssueKind.Load], Issues(Line(pickup: 50)));
        Assert.Equal([ProtectionIssueKind.Breaking], Issues(Line(breaking: 3)));
        Assert.Empty(Issues(Line(breaking: 4)));
        // 3175 A for 0.5 + 0.1 s is as much heat as 2460 A for one second.
        Assert.Equal([ProtectionIssueKind.Heat], Issues(Line(shortTime: 2.4)));
        Assert.Empty(Issues(Line(shortTime: 2.5)));
        // The fast stage takes the largest current, so what stays is a current just below it.
        Assert.Empty(Issues(Line(shortTime: 2.4, high: 2000)));
        Assert.Equal([ProtectionIssueKind.Heat], Issues(Line(shortTime: 2.4, high: 3174)));
        // A high stage alone also sees the fault.
        Assert.Equal(0, new Protection(0, 300, 0.5, 900).TripTime(1000));
        Assert.Equal(0.5, new Protection(0, 300, 0.5, 900).TripTime(899));
        Assert.Null(new Protection(0, 300, 0.5, 900).TripTime(299));
    }

    [Fact]
    public void Breakers_in_a_row_have_to_wait_for_each_other()
    {
        var engine = new GridEngine(Rural, Evening, warmUp: false);
        Assert.All(engine.StudyProtection(normal: true), c => Assert.Empty(c.Issues));
        // The breaker at the beginning opens for a fault behind the second one too, when its fast stage reaches that far.
        var reaching = Rural.ProtectionOf(Switch(Rural, "TSB/B21"))! with { HighA = 1200 };
        var tried = engine.TryProtection(reaching, normal: true);
        Assert.Equal(["TSB/B21", "B22/B23"], tried.Select(c => c.Id));
        Assert.Empty(tried[0].Issues);
        Assert.Equal(ProtectionIssueKind.Selectivity, Assert.Single(tried[1].Issues).Kind);
        // So does one that waits as long as the breaker behind it.
        Assert.Equal(ProtectionIssueKind.Selectivity, Assert.Single(engine.TryProtection(reaching with { HighA = null, TimeS = 0.6 }, normal: true)[1].Issues).Kind);
        // Nothing has changed in the network.
        Assert.All(engine.StudyProtection(normal: true), c => Assert.Empty(c.Issues));
    }

    // ---- switching ---------------------------------------------------------------------------

    [Fact]
    public void A_plan_leaves_out_what_the_protection_would_not_see()
    {
        static SwitchingPlan Manual(GridModel model)
        {
            var engine = new GridEngine(model, Evening, warmUp: false);
            engine.InjectFault(model.BranchById("TSB-B11").Index, "ana");
            engine.Advance(GridEngine.FaultLocatingTime + TimeSpan.FromMinutes(1));
            Assert.DoesNotContain(engine.Snapshot.Alarms, a => a.Key.StartsWith("blind"));
            return engine.Snapshot.Plans.Last(p => p.Kind == PlanKind.ManualRestoration);
        }
        // Without the settings nobody knows better, and the whole feeder goes to the reserve.
        var blind = Manual(Rural.WithProtections([]));
        Assert.Equal((0, null), (blind.CustomersOutAfter, blind.Protection));
        // 27 km from the other substation a short circuit gives less than 1.2 times the setting.
        var plan = Manual(Rural);
        Assert.Equal(60 + 64, plan.CustomersOutAfter); // B11 and B12
        Assert.True(plan.Limited);
        Assert.Contains("zaštita", plan.Note);
        Assert.Equal("TSD/D11", plan.Protection!.Breaker);
        Assert.InRange(plan.Protection.Sensitivity!.Value, ProtectionStudy.NeededSensitivity, ProtectionStudy.WantedSensitivity);
        // With a lower setting in the other substation everybody has supply.
        Assert.Equal(0, Manual(With(Rural, "TSD/D11", p => p with { PickupA = 140 })).CustomersOutAfter);
    }

    [Fact]
    public void Load_must_not_look_like_a_fault()
    {
        // 25 A on each feeder. The setting is fine for one of them, but not for both.
        var tight = With(With(Rural, "TSD/D11", p => p with { PickupA = 36 }), "TSB/B11", p => p with { PickupA = 36 });
        foreach (var (model, fits) in new[] { (Rural, true), (tight, false) })
        {
            var engine = new GridEngine(model, Evening, warmUp: false);
            engine.InjectFault(model.BranchById("TSB-B11").Index, "ana");
            Assert.Equal(fits, engine.Snapshot.Plans.Any(p => p.Steps.Any(s => s.Close)));
        }
    }

    [Fact]
    public void Whoever_closes_by_hand_is_warned_and_then_alarmed()
    {
        var engine = new GridEngine(Rural, Evening, warmUp: false);
        Assert.Null(engine.Preview(Switch(Rural, "TSB/B11"), false).Warning);
        engine.Operate(Switch(Rural, "TSB/B11"), false, "ana");
        var tie = Switch(Rural, "B16/D16");
        var preview = engine.Preview(tie, true);
        Assert.True(preview.Allowed);
        Assert.Contains("TSD/D11: Ne vidi", preview.Warning);
        Assert.True(engine.Operate(tie, true, "ana").Ok); // the dispatcher decides
        Assert.Contains(engine.Snapshot.Events, e => e.Source == "ana" && e.Text.Contains("uz upozorenje"));
        Assert.Equal(Severity.Critical, Assert.Single(Alarms(engine, "blind:TSD/D11")).Severity);
        Assert.Contains(engine.StudyProtection(normal: false).Single(c => c.Id == "TSD/D11").Issues, i => i.Kind == ProtectionIssueKind.Blind);
        Assert.DoesNotContain(engine.StudyProtection(normal: false), c => c.Id == "TSB/B11"); // it guards nothing now

        engine.Operate(tie, false, "ana");
        Assert.Empty(Alarms(engine, "blind:TSD/D11"));
        // The normal way back gets no warning.
        Assert.Null(engine.Preview(Switch(Rural, "TSB/B11"), true).Warning);
    }

    [Fact]
    public void What_is_wrong_in_the_normal_state_does_not_stop_anything()
    {
        // The setting of D1 is too high even for its own feeder.
        var model = With(Rural, "TSD/D11", p => p with { PickupA = 400 });
        var engine = new GridEngine(model, Evening, warmUp: false);
        Assert.Empty(Alarms(engine, "blind:TSD/D11"));
        Assert.Contains(engine.StudyProtection(normal: true).Single(c => c.Id == "TSD/D11").Issues, i => i.Kind == ProtectionIssueKind.Blind);
        engine.Operate(Switch(model, "TSD/D11"), false, "ana");
        Assert.True(engine.RequestPlan(PlanKind.ReturnToNormal, "ana").Ok);
        Assert.True(engine.ApprovePlan(engine.Snapshot.Plans.Single(p => p.Status == PlanStatus.Proposed).Id, "ana").Ok);
        engine.Advance(TimeSpan.FromMinutes(2));
        Assert.True(engine.Snapshot.IsNormalState);
        // A longer feeder would make it worse, so it takes nobody over.
        engine.InjectFault(model.BranchById("TSB-B11").Index, "ana");
        Assert.DoesNotContain(engine.Snapshot.Plans, p => p.Status != PlanStatus.Completed && p.Steps.Any(s => s.Switch == Switch(model, "B16/D16") && s.Close));
    }

    [Fact]
    public void An_outage_in_the_supply_network_makes_faults_weaker()
    {
        var plain = SampleGrid.CreateWithSupply();
        var model = plain.WithProtections([.. plain.Feeders.Select(f => new Protection(f.HeadSwitch, 600, 0.5))]);
        var engine = new GridEngine(model, Evening, warmUp: false);
        double Largest() => engine.StudyProtection(normal: false).Single(c => c.Id == "TSZ/Z11").MaxA;
        var before = Largest();
        var normal = engine.StudyProtection(normal: true).Select(c => c.MaxA).ToList();
        Assert.True(engine.OperateSupply(model.Supply!.ElementById("Grad-Zapad").SwitchFrom, false, "ana").Ok);
        Assert.True(Largest() < before - 100); // supplied through the other substation
        Assert.Equal(normal, engine.StudyProtection(normal: true).Select(c => c.MaxA));
    }

    [Fact]
    public void Planned_work_says_what_it_means_for_the_protection()
    {
        var engine = new GridEngine(Rural, Evening, warmUp: false);
        var (program, problem) = engine.PlanWork(GridElement.Find(Rural, "B14-B15")!, Evening.AddDays(2), Evening.AddDays(2).AddHours(3), []);
        Assert.Null(problem);
        Assert.Empty(program!.Dark);
        Assert.NotNull(program.Protection!.Sensitivity);
        Assert.Empty(program.Protection.Unknown);
        // Work at the beginning of the feeder leaves the nearest stations without supply rather than without protection.
        var first = engine.PlanWork(GridElement.Find(Rural, "TSB-B11")!, Evening.AddDays(2), Evening.AddDays(2).AddHours(3), []).Program!;
        Assert.Equal(["B11", "B12"], first.Dark.Select(s => s.Id).Order());
        Assert.Contains("zaštita", first.Note);
        // Nobody claims to have checked what is not known.
        var half = Rural.WithProtections([.. Rural.Protections.Where(p => p.Switch != Switch(Rural, "TSD/D11"))]);
        var unknown = new GridEngine(half, Evening, warmUp: false).PlanWork(GridElement.Find(half, "B14-B15")!, Evening.AddDays(2), Evening.AddDays(2).AddHours(3), []).Program!;
        Assert.Equal(["TSD/D11"], unknown.Protection!.Unknown);
    }

    [Fact]
    public void Reserves_are_checked_in_both_directions()
    {
        var reserves = new GridEngine(Rural, Evening, warmUp: false).StudyReserves();
        Assert.Equal(4, reserves.Count);
        Assert.All(reserves.Take(2), r => Assert.Equal(("B16/D16", false), (r.Tie, r.Fits)));
        Assert.Equal(["B1", "D1"], reserves.Take(2).Select(r => r.Lost).Order());
        Assert.All(reserves.Skip(2), r => Assert.Equal(("B24/D24", true), (r.Tie, r.Fits)));
        Assert.Empty(new GridEngine(Rural.WithProtections([]), Evening, warmUp: false).StudyReserves());
    }

    // ---- data --------------------------------------------------------------------------------

    [Fact]
    public void Settings_go_through_Excel_and_mistakes_are_named()
    {
        var back = Import(Rural);
        Assert.Empty(back.Messages);
        Assert.Equal(Rural.Protections, back.Model!.Protections);
        Assert.Equal(Rural.Substations, back.Model.Substations);
        Assert.Equal(Rural.Branches.Select(b => b.Cable), back.Model.Branches.Select(b => b.Cable));
        Assert.Equal(Rural.Protections, JsonSerializer.Deserialize<GridModel>(JsonSerializer.Serialize(Rural))!.Protections);
        // Positions and orders of a running network are kept when somebody changes a setting.
        Assert.Equal(EngineState.Fingerprint(Rural.WithProtections([])), EngineState.Fingerprint(Rural));
        Assert.Empty(Import(Rural, b => b.Worksheet("Zaštita").Delete()).Model!.Protections);

        var wrong = Import(Rural, b =>
        {
            var s = b.Worksheet("Zaštita");
            s.Cell(2, 4).Value = 100; // the fast stage below the slow one
            s.Cell(3, 5).Clear();
            s.Cell(4, 2).Clear();
            s.Cell(6, 1).Value = s.Cell(5, 1).Value;
        });
        Assert.Null(wrong.Model);
        Assert.Equal(["Zaštita, red 2", "Zaštita, red 3", "Zaštita, red 4", "Zaštita, red 6"], wrong.Errors.Select(m => m.Place).Order());
        var unknown = Import(Rural, b => { b.Worksheet("Zaštita").Cell(2, 1).Value = "NEMA"; b.Worksheet("Zaštita").Cell(3, 1).Value = "B11/B12"; });
        Assert.Contains(unknown.Errors, m => m.Place == "Zaštita, red 2" && m.Text.Contains("ne postoji"));
        Assert.Contains(unknown.Errors, m => m.Place == "Zaštita, red 3" && m.Text.Contains("nije prekidač"));
        // What is possible but wrong is said too.
        var blind = Import(Rural, b => b.Worksheet("Zaštita").Cell(2, 2).Value = 500);
        Assert.Contains(blind.Warnings, m => m.Place == "Zaštita" && m.Text.Contains("TSB/B11: Ne vidi"));
        Assert.Contains(Import(Rural, b => { var s = b.Worksheet("Napojne TS"); s.Column(s.Row(1).CellsUsed().First(c => c.GetString() == "Snaga kratkog spoja VN (MVA)").Address.ColumnNumber).Clear(); }).Warnings, m => m.Text.Contains("snage kratkog spoja"));
        Assert.Contains(Import(Rural, b => b.Worksheet("Zaštita").Row(2).Delete()).Warnings, m => m.Text.Contains("Bez podešenja") && m.Text.Contains("TSB/B11"));
    }

    [Fact]
    public void Versions_and_equipment_keep_the_settings()
    {
        Assert.True(NetworkComparison.Create(Rural, Rural.WithProtections([.. Rural.Protections.Reverse()])).IsEmpty);
        var change = Assert.Single(NetworkComparison.Create(Rural, With(Rural, "TSB/B11", p => p with { PickupA = 200, HighA = null, HighTimeS = 0 })).Changes);
        Assert.Equal((ElementGroup.Protection, "TSB/B11", true), (change.Group, change.Id, change.Important));
        Assert.Equal([("I> (A)", "180", "200"), ("I>> (A)", "900", "nema"), ("t>> (s)", "0.1", "nema")], change.Fields.Select(f => (f.Name, f.Old.Replace(',', '.'), f.New)));
        Assert.Equal(Rural.Protections, FieldMap.Create(ScadaConfig.Propose(Rural), Rural, trial: true).Map!.Model.Protections);
    }
}

using System.Text.Json;
using ClosedXML.Excel;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Scada;

namespace SmartGrid.Tests;

/// <summary>Solar plants: what they do to the network, how they are limited and what plans have to know about them.</summary>
public class PlantTests
{
    private static readonly DateTime Noon = new(2026, 6, 14, 11, 0, 0);
    private static readonly GridModel Sunny = SampleGrid.CreateWithPlants();

    private static PowerPlant Plant(GridModel model, string id) => model.Plants.Single(p => p.Id == id);
    private static PlantStatus State(GridEngine engine, string id) => engine.Snapshot.Plants[Plant(engine.Model, id).Index];
    private static EngineState Saved(GridEngine engine) => JsonSerializer.Deserialize<EngineState>(JsonSerializer.Serialize(engine.PrepareSave().State))!;

    private static ImportResult Import(GridModel model, Action<XLWorkbook>? edit = null)
    {
        using var book = new XLWorkbook(new MemoryStream(ExcelNetwork.Export(model)));
        edit?.Invoke(book);
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        stream.Position = 0;
        return ExcelNetwork.Import(stream, "x");
    }

    // ---- data --------------------------------------------------------------------------------

    [Fact]
    public void Plants_go_through_Excel_and_mistakes_are_named()
    {
        var back = Import(Sunny);
        Assert.Empty(back.Messages);
        Assert.Equal(Sunny.Plants, back.Model!.Plants);
        Assert.Equal(Sunny.Plants, JsonSerializer.Deserialize<GridModel>(JsonSerializer.Serialize(Sunny))!.Plants);
        // Positions and orders of a running network are kept by its fingerprint.
        Assert.Equal(EngineState.Fingerprint(SampleGrid.Create().WithPlants([])), EngineState.Fingerprint(Sunny));
        Assert.Empty(Import(Sunny, b => b.Worksheet("Elektrane").Delete()).Model!.Plants);
        Assert.Equal(5200, Plant(Import(Sunny, b => b.Worksheet("Elektrane").Cell(4, 5).Clear()).Model!, "SE-Z17").Kw); // the installed power

        var wrong = Import(Sunny, b =>
        {
            var s = b.Worksheet("Elektrane");
            s.Cell(3, 1).Value = "SE-Z21";
            s.Cell(4, 3).Value = "NEMA";
            s.Cell(5, 4).Value = 0;
        });
        Assert.Null(wrong.Model);
        Assert.Equal(3, wrong.Errors.Count());
        Assert.Contains(wrong.Errors, m => m.Place == "Elektrane, red 3" && m.Text.Contains("SE-Z21"));
        Assert.Contains(wrong.Errors, m => m.Place == "Elektrane, red 4" && m.Text.Contains("NEMA"));
        Assert.Contains(wrong.Errors, m => m.Place == "Elektrane, red 5" && m.Text.Contains("Instalisana"));
    }

    [Fact]
    public void Versions_show_what_changes_with_the_plants()
    {
        Assert.True(NetworkComparison.Create(Sunny, Sunny.WithPlants([.. Sunny.Plants.Reverse()])).IsEmpty);
        var changes = NetworkComparison.Create(Sunny, Sunny.WithPlants([.. Sunny.Plants.Skip(1).Select(p => p.Id == "SE-Z17" ? p with { Kw = 3000 } : p)])).Changes;
        Assert.Equal([("SE-Z17", ElementChangeKind.Changed), ("SE-Z21", ElementChangeKind.Removed)], changes.Select(c => (c.Id, c.Kind)).Order());
        Assert.All(changes, c => Assert.Equal((ElementGroup.Plant, true), (c.Group, c.Important)));
    }

    // ---- limitations -------------------------------------------------------------------------

    [Fact]
    public void A_limited_plant_delivers_less_and_the_loss_is_counted()
    {
        var engine = new GridEngine(Sunny, Noon, warmUp: false);
        var plant = Plant(Sunny, "SE-Z17");
        var (full, voltage) = (State(engine, "SE-Z17").Kw, engine.Snapshot.Flow.VoltagePu[plant.Bus]);
        Assert.InRange(full, 1000, plant.Kw);
        Assert.False(engine.LimitPlant(plant.Index, 10, false, " ", "ana").Ok);
        Assert.False(engine.LimitPlant(plant.Index, 101, false, "x", "ana").Ok);

        Assert.True(engine.LimitPlant(plant.Index, 10, false, "visok napon", "ana").Ok);
        var now = State(engine, "SE-Z17");
        Assert.Equal((400, full), (now.Kw, now.PossibleKw));
        Assert.Equal((10, false, "ana", "visok napon"), (now.Limit!.Percent, now.Limit.Disconnected, now.Limit.User, now.Limit.Reason));
        Assert.True(engine.Snapshot.Flow.VoltagePu[plant.Bus] < voltage - 0.005);
        Assert.Equal(400 + 60 * Demand.SolarFactor(Noon) * (1 - 0.8 * engine.Snapshot.Cloudiness), engine.Snapshot.PvKw[plant.Bus], 1.0);

        engine.Advance(TimeSpan.FromHours(1));
        Assert.InRange(State(engine, "SE-Z17").Limit!.EnergyKwh, 600, 3700);
        var restored = GridEngine.Restore(Sunny, Saved(engine), [], []);
        Assert.Equal(State(engine, "SE-Z17").Limit, State(restored, "SE-Z17").Limit);
        Assert.Equal(400, State(restored, "SE-Z17").Kw);

        Assert.True(engine.LimitPlant(plant.Index, 100, false, "", "ana").Ok);
        Assert.Null(State(engine, "SE-Z17").Limit);
        Assert.Equal(State(engine, "SE-Z17").PossibleKw, State(engine, "SE-Z17").Kw);
        var batch = engine.PrepareSave();
        var record = Assert.Single(batch.Curtailments);
        Assert.Equal((Noon, Noon.AddHours(1)), (record.StartedAt, record.EndedAt));
        Assert.True(record.EnergyKwh > 600);
        // A change made while the batch was being written is not lost.
        engine.LimitPlant(plant.Index, 50, false, "ponovo", "ana");
        engine.ConfirmSaved(batch);
        Assert.Equal("ponovo", Assert.Single(engine.PrepareSave().Curtailments).Reason);
    }

    [Fact]
    public void Inverters_wait_after_an_interruption()
    {
        var engine = new GridEngine(Sunny, Noon, warmUp: false);
        var plant = Plant(Sunny, "SE-Z17");
        var head = Sunny.Feeders[0].HeadSwitch;
        Assert.True(engine.Operate(head, false, "ana").Ok);
        Assert.Equal(0, State(engine, "SE-Z17").Kw);
        engine.Advance(TimeSpan.FromMinutes(2));
        Assert.True(engine.Operate(head, true, "ana").Ok);
        engine.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal((0, 0), (State(engine, "SE-Z17").Kw, engine.Snapshot.PvKw[plant.Bus]));
        Assert.Equal(Noon.AddMinutes(7), State(engine, "SE-Z17").ReturnsAt);
        Assert.True(State(engine, "SE-Z21").Kw > 0);
        engine = GridEngine.Restore(Sunny, Saved(engine), [], []); // it waits also across a restart
        Assert.Equal(0, State(engine, "SE-Z17").Kw);
        engine.Advance(TimeSpan.FromMinutes(1));
        Assert.True(State(engine, "SE-Z17").Kw > 1000);
        Assert.True(engine.Snapshot.PvKw[Sunny.BusById("Z16").Index] > 0);
        Assert.Null(State(engine, "SE-Z17").ReturnsAt);
    }

    [Fact]
    public void A_new_network_takes_the_limitations_over()
    {
        var engine = new GridEngine(Sunny, Noon, warmUp: false);
        engine.LimitPlant(Plant(Sunny, "SE-Z17").Index, 0, true, "radovi", "ana");
        GridModel Other(Func<PowerPlant, bool> keep) => Sunny.WithSwitches([.. Sunny.Switches.Select(s => s.Id == "Z11/Z12" ? s with { Remote = true } : s)])
            .WithPlants([.. Sunny.Plants.Where(keep).Reverse().Select((p, i) => p with { Index = i })]);
        Assert.Contains("SE-Z17", Assert.Single(NetworkChange.Plan(Sunny, engine.PrepareSave().State, Other(p => p.Id != "SE-Z17")).Blockers));
        var next = engine.ContinueWith(Other(p => p.Id != "SE-Z21"), "admin");
        Assert.True(State(next, "SE-Z17").Limit!.Disconnected);
        Assert.Equal(0, State(next, "SE-Z17").Kw);
        Assert.Null(State(next, "SE-I17").Limit);
    }

    // ---- plans -------------------------------------------------------------------------------

    private static (GridEngine Engine, SwitchingPlan Plan) Isolated(GridModel model, string element)
    {
        var engine = new GridEngine(model, Noon, warmUp: false);
        Assert.True(engine.RequestIsolation(GridElement.Find(model, element)!, new(element, 7, "nalog 7", Noon.AddHours(4)), _ => null, "ana").Ok);
        return (engine, engine.Snapshot.Plan!);
    }

    [Fact]
    public void A_plan_limits_the_plants_that_a_reserve_cannot_take_and_frees_them_on_return()
    {
        var (engine, plan) = Isolated(Sunny, "Z13");
        var check = plan.Production!;
        Assert.True(check.Loading > 100);
        Assert.Equal(["SE-I17", "SE-Z17"], check.Limits.Select(l => l.Plant).Order()); // the one on the other feeder is not to blame
        Assert.True(check.Solved);
        Assert.InRange(check.LoadingAfter, 80, 100);
        Assert.True(check.VoltageAfter <= PlantStudy.MaxVoltagePu);
        Assert.All(engine.Snapshot.Plants, p => Assert.Null(p.Limit));

        engine.LimitPlant(Plant(Sunny, "SE-I17").Index, 20, false, "kvar na invertoru", "ana"); // already lower than needed
        Assert.True(engine.ApprovePlan(plan.Id, "ana").Ok);
        // Before the first switch moves.
        Assert.Equal(Sunny.NormalState(), engine.Snapshot.Closed);
        var limit = State(engine, "SE-Z17").Limit!;
        Assert.InRange(limit.Percent, 30, 95);
        Assert.Equal((plan.Id, "FLISR"), (limit.Plan, limit.User));
        Assert.Equal("ana", State(engine, "SE-I17").Limit!.User);

        engine.Advance(TimeSpan.FromHours(1));
        Assert.True(engine.Snapshot.Flow.LoadingPercent.Max() <= 101);
        Assert.NotNull(State(engine, "SE-Z17").Limit);
        Assert.True(engine.Release(7, "ana").Ok);
        Assert.True(engine.ApprovePlan(engine.Snapshot.Plans.Single(p => p.IsActive).Id, "ana").Ok);
        engine.Advance(TimeSpan.FromHours(1));
        Assert.Equal(Sunny.NormalState(), engine.Snapshot.Closed);
        Assert.Null(State(engine, "SE-Z17").Limit);
        Assert.Equal("ana", State(engine, "SE-I17").Limit!.User); // what a person has decided stays
    }

    [Fact]
    public void Planned_works_show_what_the_sun_asks_for()
    {
        var engine = new GridEngine(Sunny, Noon, warmUp: false);
        WorkProgram Plan(string element, int hour, int hours)
        {
            var from = Noon.Date.AddDays(1).AddHours(hour);
            var (program, problem) = engine.PlanWork(GridElement.Find(Sunny, element)!, from, from.AddHours(hours), []);
            Assert.True(program is not null, problem);
            return JsonSerializer.Deserialize<WorkProgram>(JsonSerializer.Serialize(program))!;
        }
        var day = Plan("Z13", 8, 7);
        Assert.Equal(2, day.Production!.Limits.Count);
        Assert.Empty(day.Plants);
        Assert.Equal(250, day.RoofKwp);
        Assert.Null(Plan("Z13", 22, 5).Production); // there is no sun
        Assert.Equal("SE-Z17", Assert.Single(Plan("Z17", 8, 4).Plants).Id);
        Assert.Empty(Plan("Z16-Z17", 8, 4).Plants); // the cable does not include the station at its end
    }

    [Fact]
    public void Nobody_works_next_to_a_plant_that_is_not_disconnected()
    {
        var (engine, plan) = Isolated(Sunny, "Z17");
        Assert.True(engine.ApprovePlan(plan.Id, "ana").Ok);
        engine.Advance(TimeSpan.FromHours(1));
        var (element, plant) = (GridElement.Find(Sunny, "Z17")!, Plant(Sunny, "SE-Z17").Index);
        Assert.Contains("SE-Z17", engine.WorkObstacle(element, 7));
        engine.LimitPlant(plant, 0, false, "ograničena", "ana"); // without output is not the same as separated
        Assert.NotNull(engine.WorkObstacle(element, 7));
        Assert.True(engine.LimitPlant(plant, 0, true, "rad u stanici", "ana").Ok);
        Assert.Null(engine.WorkObstacle(element, 7));
        var refused = engine.LimitPlant(plant, 100, false, "", "ana");
        Assert.False(refused.Ok);
        Assert.Contains("nalogu 7", refused.Message);
        Assert.True(engine.Release(7, "ana").Ok);
        Assert.True(engine.LimitPlant(plant, 100, false, "", "ana").Ok);
    }

    // ---- equipment ---------------------------------------------------------------------------

    [Fact]
    public void With_equipment_the_system_asks_and_a_person_records_the_agreement()
    {
        var map = FieldMap.Create(ScadaConfig.Propose(Sunny), Sunny, trial: true).Map!;
        Assert.Equal(Sunny.Plants, map.Model.Plants);
        Assert.Equal(Sunny.Plants.Count, map.Config.Signals.Count(s => s.Kind == SignalKind.Plant));
        var engine = new GridEngine(map.Model, Noon, live: map.Setup);
        engine.Receive([.. Sunny.Switches.Where(s => map.Setup.Telemetered[s.Index]).Select(s => new FieldValue(SignalKind.Position, s.Index, s.NormallyClosed ? 1 : 0, true))]);
        engine.SetControl(true, "admin");
        var plant = Plant(Sunny, "SE-Z17");
        engine.Receive([new(SignalKind.Plant, plant.Index, 2345, true)]);
        engine.Tick(TimeSpan.FromSeconds(1));
        Assert.Equal((2345, 2345), (State(engine, "SE-Z17").Kw, State(engine, "SE-Z17").MeasuredKw));
        Assert.InRange(engine.Snapshot.PvKw[plant.Bus], 2345, 2345 + 60);

        Assert.True(engine.RequestIsolation(GridElement.Find(Sunny, "Z13")!, new("Z13", 7, "nalog 7", Noon.AddHours(4)), _ => null, "ana").Ok);
        Assert.True(engine.ApprovePlan(engine.Snapshot.Plan!.Id, "ana").Ok);
        Assert.Null(State(engine, "SE-Z17").Limit);
        Assert.InRange(State(engine, "SE-Z17").Request!.Percent, 10, 95);
        Assert.Contains(engine.Snapshot.Alarms, a => a.Active && a.Text.Contains("Dogovori sa SE-Z17"));
        Assert.Equal(State(engine, "SE-Z17").Request, Saved(engine).PlantRequests!["SE-Z17"]);

        Assert.True(engine.LimitPlant(plant.Index, 40, false, "dogovoreno", "ana").Ok);
        Assert.Null(State(engine, "SE-Z17").Request);
        Assert.Contains(engine.Snapshot.Alarms, a => a.Active && a.Text.Contains("SE-Z17 daje više snage"));
        engine.Receive([new(SignalKind.Plant, plant.Index, 1500, true)]);
        engine.Tick(TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(engine.Snapshot.Alarms, a => a.Active && a.Text.Contains("SE-Z17"));
        // Without the measurement the system estimates again.
        engine.Receive([new(SignalKind.Plant, plant.Index, 0, false)]);
        engine.Tick(TimeSpan.FromSeconds(1));
        Assert.Null(State(engine, "SE-Z17").MeasuredKw);
        Assert.Equal(1600, State(engine, "SE-Z17").Kw);
    }

    [Fact]
    public void A_plant_that_is_off_on_paper_but_still_delivers_stops_the_work()
    {
        var map = FieldMap.Create(ScadaConfig.Propose(Sunny), Sunny, trial: true).Map!;
        var engine = new GridEngine(map.Model, Noon, live: map.Setup);
        engine.Receive([.. Sunny.Switches.Where(s => map.Setup.Telemetered[s.Index]).Select(s => new FieldValue(SignalKind.Position, s.Index, s.NormallyClosed ? 1 : 0, true))]);
        engine.SetControl(true, "admin");
        var (element, plant) = (GridElement.Find(Sunny, "Z17")!, Plant(Sunny, "SE-Z17").Index);
        Assert.True(engine.Operate(Sunny.SwitchById("Z17/Z16").Index, false, "ana").Ok);
        Assert.True(engine.ConfirmCrew(engine.Snapshot.CrewJobs.Single().Id, "ana").Ok);
        Assert.True(engine.Secure(element.Boundary(Sunny), 8, "nalog 8", "ana").Ok);
        Assert.True(engine.LimitPlant(plant, 0, true, "rad", "ana").Ok);

        engine.Receive([new(SignalKind.Plant, plant, 100, true)]); // far below the tolerance for a limited plant
        engine.Tick(TimeSpan.FromSeconds(1));
        Assert.Contains(engine.Snapshot.Alarms, a => a.Active && a.Severity == Severity.Critical && a.Text.Contains("SE-Z17 je upisana kao isključena"));
        Assert.Contains("merenje pokazuje 100 kW", engine.WorkObstacle(element, 8));
        engine.Receive([new(SignalKind.Plant, plant, 1, true)]);
        engine.Tick(TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(engine.Snapshot.Alarms, a => a.Active && a.Text.Contains("SE-Z17"));
        Assert.Null(engine.WorkObstacle(element, 8));
    }

    // ---- studies -----------------------------------------------------------------------------

    [Fact]
    public void The_present_state_is_checked_for_the_coming_hours()
    {
        Assert.All(new GridEngine(Sunny, Noon, warmUp: false).StudyPlants(), x => Assert.True(x.Check.Fits));
        Assert.Empty(new GridEngine(Sunny, Noon.Date.AddHours(22), warmUp: false).StudyPlants()); // after sunset

        // Panels on roofs alone: there is nobody to limit, and the system says so.
        var roofs = new GridBuilder(10).Source("S", "S", 0, 0, 40, 5).Station("A", "A", 1, 0, 100, 10, LoadProfile.Residential, 9000)
            .Feeder("F", "S", "A", 2, SampleGrid.Al150).Build();
        var check = Assert.Single(new GridEngine(roofs, Noon, warmUp: false).StudyPlants()).Check;
        Assert.False(check.Solved);
        Assert.Empty(check.Limits);

        var plant = roofs.WithPlants([new(0, "SE", "SE", 1, 9000, 9000)]);
        plant = new GridModel
        {
            NominalKv = 10, Buses = [plant.Buses[0], plant.Buses[1] with { PvKwp = 0 }], Branches = plant.Branches, Switches = plant.Switches,
            Substations = plant.Substations, Feeders = plant.Feeders, Plants = plant.Plants,
        };
        var engine = new GridEngine(plant, Noon, warmUp: false);
        var advice = Assert.Single(engine.StudyPlants()).Check;
        Assert.True(advice.Solved);
        Assert.Equal(0, Assert.Single(advice.Limits).Percent % 5);
        Assert.True(engine.LimitPlant(0, advice.Limits[0].Percent, false, "predlog", "ana").Ok);
        Assert.True(Assert.Single(engine.StudyPlants()).Check.Fits);
    }

    [Fact]
    public void The_forecast_follows_the_sun()
    {
        var engine = new GridEngine(Sunny, Noon.Date, warmUp: false);
        var points = engine.ForecastPlants(0);
        Assert.Equal(49, points.Count);
        Assert.Equal(0, points[0].ProductionKw);
        var top = points.MaxBy(p => p.ProductionKw)!;
        Assert.InRange(top.Time.Hour, 10, 13);
        Assert.True(top.SubstationKw < 0);
        Assert.Equal("Z17", top.MaxAt);
        engine.LimitPlant(Plant(Sunny, "SE-Z17").Index, 0, true, "x", "ana");
        Assert.True(engine.ForecastPlants(0).Max(p => p.ProductionKw) < top.ProductionKw - 3000);
    }

    [Fact]
    public void The_largest_new_plant_is_the_last_one_that_fits()
    {
        var engine = new GridEngine(SampleGrid.Create(), Noon, warmUp: false);
        foreach (var station in new[] { "Z11", "Z17", "I27" })
        {
            var bus = engine.Model.BusById(station).Index;
            ConnectionCheck Check(double kw) => engine.CheckConnection(bus, kw, 1.05, 2)!;
            var largest = Check(500).Largest;
            Assert.True(largest > 500);
            Assert.True(Check(largest).Fits);
            Assert.False(Check(largest + 50).Fits);
            Assert.True(Check(1000).VoltageAfter > Check(1000).VoltageBefore);
        }
        // Further from the substation the same plant changes the voltage more.
        Assert.True(engine.CheckConnection(engine.Model.BusById("Z17").Index, 1000, 1.05, 2)!.Change > 2 * engine.CheckConnection(engine.Model.BusById("Z11").Index, 1000, 1.05, 2)!.Change);
    }
}

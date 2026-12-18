using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Scada;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;
using SmartGrid.Web.Training;

namespace SmartGrid.Tests;

public class IslandSupplyTests
{
    private static readonly DateTime Evening = new(2026, 12, 18, 19, 0, 0);

    [Fact]
    public void Customers_of_a_working_island_have_voltage_until_the_battery_stops()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening, warmUp: false);
        Assert.True(engine.Operate(model.SwitchById("TSZ/Z21").Index, false, "ana").Ok);
        var dark = engine.Snapshot.CustomersOut;
        var outage = Assert.Single(engine.Snapshot.Outages, o => o.EndedAt is null);
        var island = engine.StudyIslands([new("BAT-1", model.BusById("Z25").Index, 6000, 8000, 80)]).Single();
        Assert.True(island.Fits);

        Assert.True(engine.StartIslandRun(island.Source, island.Buses, island.UsableKwh, "ana").Ok);
        var s = engine.Snapshot;
        Assert.Equal(dark - island.Customers, s.CustomersOut);
        Assert.All(island.Buses, b => Assert.True(s.Supplied(b)));
        Assert.All(island.Buses.Where(b => !model.IsBranchNode(b)), b => Assert.Equal("BAT-1", s.Islanded[b]));
        // The interruption of the island's stations has ended; when the island took all of them, so has the outage.
        Assert.DoesNotContain(s.Outages, o => o.Stations.Any(x => x.Station == "Z25" && x.To is null));

        // The battery runs down: the island stops, and its stations are without supply again, in an outage of their own.
        engine.Advance(TimeSpan.FromHours(10));
        s = engine.Snapshot;
        Assert.NotNull(engine.IslandRuns.Single().Stopped);
        Assert.Empty(s.Islanded);
        Assert.Equal(dark, s.CustomersOut);
        Assert.Contains(s.Outages, o => o.EndedAt is null && o.Id != outage.Id && o.Stations.Any(x => x.Station == "Z25" && x.To is null));
    }

    [Fact]
    public void An_island_whose_part_gets_supply_from_the_network_no_longer_counts()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening, warmUp: false);
        Assert.True(engine.Operate(model.SwitchById("TSZ/Z21").Index, false, "ana").Ok);
        var island = engine.StudyIslands([new("BAT-1", model.BusById("Z25").Index, 6000, 1000, 80)]).Single();
        Assert.True(engine.StartIslandRun(island.Source, island.Buses, island.UsableKwh, "ana").Ok);
        Assert.NotEmpty(engine.Snapshot.Islanded);
        Assert.True(engine.Operate(model.SwitchById("TSZ/Z21").Index, true, "ana").Ok);
        Assert.Empty(engine.Snapshot.Islanded);
        Assert.Equal(0, engine.Snapshot.CustomersOut);
        Assert.True(engine.EndIslandRun("BAT-1", "ana").Ok);
        Assert.Equal(0, engine.Snapshot.CustomersOut);
    }
}

public class TransformerAllowanceTests
{
    [Fact]
    public void A_cool_transformer_may_carry_more_for_a_few_hours_and_a_hot_one_less()
    {
        var cool = TransformerAgeing.Allowed(45, 0.5, 4);
        // Already hot and loaded: its winding is near the limit now, so it has to carry less than it does.
        var hot = TransformerAgeing.Allowed(110, 1.3, 4);
        Assert.InRange(cool, 1.05, TransformerAgeing.MostLoading);
        Assert.InRange(hot, TransformerAgeing.LeastLoading, 1.29);
        Assert.True(hot < cool);
        Assert.True(TransformerAgeing.Allowed(45, 0.5, 1) >= cool); // a shorter time allows more
        // The model holds: at the allowed loading the limits are just reached, not passed.
        var ambient = TransformerAgeing.Ambient(45, 0.5);
        var oil = TransformerAgeing.TopOilAfter(45, ambient, cool, 4);
        Assert.True(oil + TransformerAgeing.HotSpotGradient * Math.Pow(cool, TransformerAgeing.WindingExponent) <= TransformerAgeing.EmergencyHotSpot + 0.01);
    }

    [Fact]
    public void Plans_say_what_the_transformers_of_the_substations_may_carry()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, new DateTime(2026, 12, 18, 19, 0, 0), warmUp: false);
        engine.SetTransformerTemperatures(model.Substations.ToDictionary(s => s.Index, _ => 35.0));
        var allowance = Assert.Single(engine.Allowances, a => a.Substation == 0);
        Assert.True(allowance.Percent > 100);
        Assert.True(engine.InjectFault(model.Branches.First(b => b.Id == "Z24-Z25").Index, "ana").Ok);
        Assert.True(SpinWait.SpinUntil(() => engine.Snapshot.PlansPending == 0, TimeSpan.FromSeconds(30)));
        Assert.Contains(engine.Snapshot.Plans, p => p.Note?.Contains("po temperaturi ulja") == true);

        // Without a fresh reading the transformers are judged by their rating again.
        engine.SetTransformerTemperatures(new Dictionary<int, double>());
        Assert.Empty(engine.Allowances);
    }
}

public class FaultPinpointTests
{
    [Fact]
    public void The_current_and_the_indicators_together_leave_one_section()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, new DateTime(2026, 12, 18, 19, 0, 0), warmUp: false);
        // Behind Z14 the current would fit the tie cable to Z24 as well, which has no indicator at its far end; Z16 has no tie.
        var branch = model.Branches.First(b => b.Id == "Z16-Z17").Index;
        Assert.True(engine.InjectFault(branch, "ana").Ok);
        var fault = Assert.Single(engine.Snapshot.Faults);
        var feeder = model.FeederOfHead(fault.TrippedBreaker);
        var amps = engine.SimulatedFaultCurrent(fault, FaultType.ThreePhase)!.Value;

        // The indicators of the stations the current went through, and of the one behind that saw nothing.
        var passage = engine.FaultPassage();
        engine.SetStationIndicators(model.Buses.Where(b => !b.IsSource).ToDictionary(b => b.Index, b => (passage.Contains(b.Index), DateTime.UtcNow)));
        engine.Advance(TimeSpan.FromMinutes(1));
        engine.SetStationIndicators(model.Buses.Where(b => !b.IsSource).ToDictionary(b => b.Index, b => (passage.Contains(b.Index), DateTime.UtcNow.AddSeconds(5))));

        var place = engine.PinpointFault(feeder, amps, FaultType.ThreePhase, "zapisu sa releja Z1.cfg", fault.OccurredAt);
        Assert.NotNull(place);
        Assert.Equal(branch, place.Branch);
        Assert.Equal("Z16", place.FromBus);
        Assert.Same(place, engine.Snapshot.FaultPlaces[fault.Id]);
        Assert.Contains(engine.Snapshot.Events, e => e.Text.Contains("Mesto kvara po zapisu sa releja Z1.cfg"));
        // Asked again, nothing changes and nothing more is written.
        var events = engine.Snapshot.Events.Count;
        engine.PinpointFault(feeder, amps, FaultType.ThreePhase, "zapisu sa releja Z1.cfg", fault.OccurredAt);
        Assert.Equal(events, engine.Snapshot.Events.Count);
    }

    [Fact]
    public void Without_a_zone_a_current_that_fits_two_branches_gives_no_place()
    {
        var model = SampleGrid.Create();
        var location = new FaultLocation("Z1", 1000, FaultType.ThreePhase, 1, 2000, 500,
        [
            new(model.Branches.First(b => b.Id == "Z14-Z15").Index, "Z14-Z15", "Z14", "Z15", 0.7, 0.2, 2.8, 1100, 900, true, false),
            new(model.Branches.First(b => b.Id == "Z16-Z17").Index, "Z16-Z17", "Z16", "Z17", 0.6, 0.5, 2.5, 1100, 900, true, false),
        ]);
        Assert.Null(FaultPinpoint.Place(model, location, 1, new HashSet<int>(), "x", DateTime.Now));
        var zone = new HashSet<int> { model.BranchNode(model.Branches.First(b => b.Id == "Z16-Z17").Index) };
        Assert.Equal("Z16-Z17", FaultPinpoint.Place(model, location, 1, zone, "x", DateTime.Now)!.Section);
    }
}

public class TrainingIndicatorTests : AppTest
{
    [Fact]
    public void An_exercise_with_indicators_narrows_the_zone_as_in_a_network_with_sensors()
    {
        var model = SampleGrid.Create();
        var start = new DateTime(2026, 12, 18, 19, 0, 0);
        var scenario = new TrainingScenario("Indikatori", "", start, 30, 100, true, [new(1, TrainingEventKind.Fault, "Z24-Z25")]) { Indicators = true };
        var run = new TrainingRun(model, scenario, "ana");
        run.Advance(TimeSpan.FromMinutes(3));
        Assert.Contains(run.Engine.Snapshot.Events, e => e.Text.Contains("suzili zonu kvara"));
        var plain = new TrainingRun(model, scenario with { Indicators = false }, "ana");
        plain.Advance(TimeSpan.FromMinutes(3));
        Assert.DoesNotContain(plain.Engine.Snapshot.Events, e => e.Text.Contains("suzili zonu kvara"));
    }

    [Fact]
    public async Task A_day_that_happened_becomes_an_exercise()
    {
        var app = Start();
        var services = app.Services;
        var (host, factory) = (services.GetRequiredService<GridHost>(), services.GetRequiredService<IDbContextFactory<DmsDb>>());
        var scope = host.Current.Scope;
        var day = new DateOnly(2026, 12, 10);
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.Outages.AddRange(
                new OutageRow { Key = Guid.NewGuid(), Scope = scope, Origin = OutageOrigin.Trip, Device = "TSZ/Z21", Feeder = "Z2", Section = "Z24-Z25", StartedAt = new DateTime(2026, 12, 10, 14, 20, 0) },
                new OutageRow { Key = Guid.NewGuid(), Scope = scope, Origin = OutageOrigin.Trip, Device = "TSZ/Z11", Feeder = "Z1", Section = "Z14-Z15", StartedAt = new DateTime(2026, 12, 10, 15, 5, 0) },
                new OutageRow { Key = Guid.NewGuid(), Scope = scope, Origin = OutageOrigin.Trip, Device = "TSZ/Z11", Feeder = "Z1", Section = "NEMA", StartedAt = new DateTime(2026, 12, 10, 16, 0, 0) },
                new OutageRow { Key = Guid.NewGuid(), Scope = scope, Origin = OutageOrigin.Trip, Device = "TSZ/Z11", Feeder = "Z1", Section = "Z12-Z13", StartedAt = new DateTime(2026, 12, 11, 9, 0, 0) });
            await db.SaveChangesAsync();
        }
        using var request = services.CreateScope();
        var desk = ActivatorUtilities.CreateInstance<TrainingDesk>(request.ServiceProvider, await WebTests.SignInAsync(app, "admin", Roles.Administrator));
        var made = await desk.FromDayAsync(day, indicators: true);
        Assert.True(made.Ok, made.Message);
        Assert.False((await desk.FromDayAsync(day.AddDays(-5), true)).Ok);

        await using var check = await factory.CreateDbContextAsync();
        var row = await check.TrainingScenarios.AsNoTracking().SingleAsync();
        var scenario = (await desk.ScenarioAsync(row.Id))!;
        Assert.True(scenario.Indicators);
        Assert.Equal(new DateTime(2026, 12, 10, 14, 10, 0), scenario.Start);
        Assert.Equal([("Z24-Z25", 10.0), ("Z14-Z15", 55.0)], scenario.Events.Select(e => (e.Element, e.Minute)));
        Assert.Empty(scenario.Problems(host.Current.Model));
    }
}

[Collection(RealTime.Name)]
public class FirstContactTests
{
    private static readonly string[] Variables =
    [
        "LLN0$ST$Mod$stVal", "Q0XCBR1$ST$Pos$stVal", "Q0XCBR1$ST$Pos$q", "Q0CSWI1$CO$Pos$Oper", "Q0CSWI1$ST$Pos$stVal",
        "PTOC1$ST$Op$general", "MMXU1$MX$TotW$mag$f", "MMXU1$MX$Hz$mag$f", "MMXU1$MX$A$phsA$cVal$mag$f",
    ];

    [Fact]
    public async Task The_device_says_what_it_has_and_the_list_of_signals_is_compared_with_it()
    {
        var model = SampleGrid.Create();
        var asked = new List<(int, string?, string?)>();
        await using var server = new MmsTestServer
        {
            Other = pdu =>
            {
                var service = pdu.Children().Skip(1).First();
                if (service.Tag != MmsNames.Service) return null;
                var q = MmsNames.Asked(service);
                lock (asked) asked.Add(q);
                // Names in two parts, as devices with long lists give them.
                return q switch
                {
                    (MmsNames.Domain, null, _) => MmsNames.Answer(["TSZ_Z11", "TSZ_Z21"], false),
                    (MmsNames.NamedVariable, var d, null) => MmsNames.Answer(Variables.Take(5), true),
                    (MmsNames.NamedVariable, var d, _) => MmsNames.Answer(Variables.Skip(5), false),
                    _ => null,
                };
            },
        };
        var connection = new ScadaConnection("Rele TSZ", "127.0.0.1", server.Port, Protocol: FieldProtocol.Iec61850);
        var config = new ScadaConfig([connection],
        [
            new("Rele TSZ", 1, 1, SignalKind.Position, "TSZ/Z11", Reference: "TSZ_Z11/Q0XCBR1.Pos"),
            new("Rele TSZ", 1, 2, SignalKind.Position, "TSZ/Z21", Reference: "TSZ_Z21/Q0XCBR2.Pos"),
        ]);
        var offer = await FirstContactDesk.AskAsync(connection, config, model);
        Assert.Null(offer.Problem);
        Assert.Contains((MmsNames.NamedVariable, "TSZ_Z11", "Q0CSWI1$ST$Pos$stVal"), asked);

        Assert.Equal(12, offer.Lines.Count); // six useful data objects in each of two logical devices
        Assert.Equal("TSZ/Z11", offer.Lines.Single(l => l.Point.Reference == "TSZ_Z11/Q0XCBR1.Pos").Used!.Element);
        var command = offer.Lines.Single(l => l.Point.Reference == "TSZ_Z21/Q0CSWI1.Pos").Proposed!;
        Assert.Equal((SignalKind.Command, "TSZ/Z21"), (command.Kind, command.Element));
        Assert.True(command.Address > 2); // after the addresses the list already uses
        Assert.Equal("TSZ_Z11/MMXU1.TotW.mag.f", offer.Lines.Single(l => l.Point.Reference == "TSZ_Z11/MMXU1.TotW").Proposed!.Reference);
        Assert.Equal("sistem ovaj podatak još ne koristi", offer.Lines.Single(l => l.Point.Reference == "TSZ_Z11/MMXU1.Hz").Note);
        Assert.Equal("TSZ_Z21/Q0XCBR2.Pos", Assert.Single(offer.Missing).Reference);
        Assert.Equal(9, offer.Proposed.Count()); // all but the one in the list and the two frequencies
        Assert.Equal(offer.Proposed.Count(), offer.Proposed.Select(p => p.Address).Distinct().Count());
    }

    [Fact]
    public async Task A_device_that_does_not_answer_is_reported_plainly()
    {
        var connection = new ScadaConnection("Nema", "127.0.0.1", 1, Protocol: FieldProtocol.Iec61850);
        FirstContactDesk.ConnectTime = TimeSpan.FromSeconds(2);
        try
        {
            var offer = await FirstContactDesk.AskAsync(connection, new([connection], []), SampleGrid.Create());
            Assert.NotNull(offer.Problem);
            Assert.Empty(offer.Lines);
        }
        finally { FirstContactDesk.ConnectTime = TimeSpan.FromSeconds(10); }
    }

    [Fact]
    public void References_and_names_are_read_the_way_devices_write_them()
    {
        Assert.Equal("XCBR", Iec61850Offer.LogicalNodeClass("Q0XCBR1"));
        Assert.Equal("MMXU", Iec61850Offer.LogicalNodeClass("MMXU12"));
        Assert.Equal("LD/XCBR1.Pos", FirstContactDesk.DataObject("LD/XCBR1.Pos.stVal"));
        Assert.Equal("LD/MMXU1.TotW", FirstContactDesk.DataObject("LD/MMXU1.TotW.mag.f [MX]"));
        var model = SampleGrid.Create();
        Assert.Equal("Z13/Z14", FirstContactDesk.Element(model, SignalKind.Position, "TS_Z13/Z14/XCBR1.Pos"));
        Assert.Null(FirstContactDesk.Element(model, SignalKind.Position, "IED1/XCBR1.Pos"));
    }
}

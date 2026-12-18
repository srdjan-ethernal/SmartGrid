using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>N-1 above the feeders, places for remote switches, growth of the network and regulators in CIM, without the application.</summary>
public sealed class NetworkPlanningTests
{
    private static readonly DateTime Evening = new(2026, 12, 18, 18, 0, 0);

    [Fact]
    public void A_substation_that_loses_its_transformer_hands_over_what_the_neighbours_can_take()
    {
        var model = SampleGrid.Create();
        var result = new GridEngine(model, Evening, warmUp: false).StudyContingencies();
        Assert.Equal(["TSZ", "TSI"], result.Supply.Select(s => s.Element).Order().Reverse());
        var west = result.Supply.Single(s => s.Element == "TSZ");
        Assert.Equal(SupplyOutageKind.Substation, west.Kind);
        Assert.Equal(["TS 35/10 Zapad"], west.Lost);
        var customers = model.Buses.Where(b => Topology.Trace(model, model.NormalState()).NodeSubstation[b.Index] == 0 && !b.IsSource).Sum(b => b.Customers);
        Assert.Equal(customers, west.CustomersOff);
        // The other substation takes a part through the ties, not all of it.
        Assert.InRange(west.WaitCrew, 1, west.CustomersOff - 1);
        Assert.True(west.Limited);
        Assert.True(west.Steps > 0);
        Assert.Equal(ContingencyOutcome.Lost, west.Outcome);
        Assert.Empty(west.SupplySwitching);
    }

    [Fact]
    public void The_supply_network_is_switched_first_remote_before_crews()
    {
        var model = SampleGrid.CreateWithSupply();
        var meshed = new GridEngine(model, Evening, warmUp: false).StudyContingencies();
        Assert.Equal(model.Substations.Count + 5, meshed.Supply.Count);
        // The 35 kV ring keeps every substation supplied when one line or transformer is out.
        Assert.All(meshed.Supply.Where(s => s.Kind != SupplyOutageKind.Substation), s =>
        {
            Assert.Equal((0, 0, false), (s.CustomersOff, s.WaitCrew, s.Overloaded));
            Assert.InRange(s.SupplyLoading, 1, 100);
        });

        // With the ring open at Istok the loss of the line to Zapad leaves Zapad without supply until the ring is closed.
        var net = model.Supply!;
        SupplyNetwork Open(bool remote) => net.WithSwitches([.. net.Switches.Select(s => s.Id == "Zapad-Istok/I35" ? s with { NormallyClosed = false, Remote = remote } : s)]);
        var radial = new GridEngine(model.WithSupply(Open(remote: true)), Evening, warmUp: false).StudyContingencies().Supply.Single(s => s.Element == "Grad-Zapad");
        Assert.Equal(["TS 35/10 Zapad"], radial.Lost);
        Assert.Equal(["Zapad-Istok/I35"], radial.SupplySwitching);
        Assert.Equal((0, 0), (radial.WaitRemote, radial.WaitCrew));
        Assert.True(radial.CustomersOff > 0);
        var manual = new GridEngine(model.WithSupply(Open(remote: false)), Evening, warmUp: false).StudyContingencies().Supply.Single(s => s.Element == "Grad-Zapad");
        Assert.Equal(["Zapad-Istok/I35"], manual.SupplySwitching);
        Assert.Equal(0, manual.WaitCrew);
        Assert.True(manual.WaitRemote > 0);
        Assert.Equal(ContingencyOutcome.Crew, manual.Outcome);
    }

    [Fact]
    public void Only_what_has_lost_its_reserve_since_the_last_check_is_news()
    {
        var result = new GridEngine(SampleGrid.Create(), Evening, warmUp: false).StudyContingencies();
        var all = ContingencyChecks.News(null, result);
        Assert.Equal(result.Feeders.Count(f => f.Lost > 0) + result.Supply.Count(s => s.WaitCrew > 0 || s.Overloaded), all.Count);
        Assert.All(all.Values, a => Assert.Equal(Severity.Warning, a.Severity));
        Assert.Contains("izvod Z1 je bez rezerve", all["n1:Z1"].Text);
        Assert.Empty(ContingencyChecks.News(result, result));
        var better = result with { Faults = [.. result.Faults.Where(f => f.FeederId != "Z2")] };
        Assert.Equal(["n1:Z2"], ContingencyChecks.News(better, result).Keys);
    }

    [Fact]
    public void Remote_switches_go_where_they_save_most_customer_minutes_for_the_money()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening, warmUp: false);
        var options = new PlacementOptions(Most: 4);
        var result = engine.StudyPlacement(options);
        Assert.Equal([1, 2, 3, 4], result.Chosen.Select(c => c.Rank));
        Assert.All(result.Chosen, c => Assert.True(c.SavedMinutes > 0 && c.Cost > 0));
        Assert.Equal(model.TotalCustomers, result.Customers);
        Assert.True(result.SaidiAfter < result.SaidiBefore);
        Assert.Equal(result.MinutesAfter / model.TotalCustomers, result.SaidiAfter, 9);
        Assert.Equal(result.Chosen.Sum(c => c.Cost), result.Cost);

        // With the chosen places in the network the same calculation gives what the study promised.
        var ids = result.Chosen.Select(c => c.Switch).ToHashSet();
        var better = model.WithSwitches([.. model.Switches.Select(s => ids.Contains(s.Id) ? s with { Remote = true, Kind = s.Kind == SwitchKind.Fixed ? SwitchKind.LoadBreak : s.Kind } : s)]);
        var again = new GridEngine(better, Evening, warmUp: false).StudyPlacement(options with { Most = 0 });
        Assert.Equal(result.MinutesAfter, again.MinutesBefore, 3);
        Assert.Empty(again.Chosen);

        // A section that failed often counts so.
        var history = new Dictionary<string, double> { ["Z14-Z15"] = 5 };
        Assert.True(engine.StudyPlacement(options with { Most = 1 }, history).MinutesBefore > result.MinutesBefore);
    }

    [Fact]
    public void Minutes_of_one_fault_follow_the_way_each_customer_gets_supply_back()
    {
        var times = new OutageTimes(2, 50, 300);
        var fault = new Contingency(0, "Z1", 0, "Z12", ["Z12"], CustomersInSection: 100, CustomersOff: 1000, WaitRemote: 300, WaitCrew: 50, 0, 0, false, 3);
        Assert.Equal(100 * 300 + 600 * 2 + 250 * 50 + 50 * 300, SwitchPlacementStudy.Minutes(fault, times));
    }

    [Fact]
    public void The_plan_of_development_tells_the_first_year_of_every_limit()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening, warmUp: false);
        var calm = engine.StudyGrowth(new(), []);
        Assert.Equal(11, calm.Years.Count);
        Assert.Equal(Enumerable.Range(2026, 11), calm.Years.Select(y => y.Year));
        Assert.True(calm.Years.Zip(calm.Years.Skip(1)).All(p => p.Second.PeakKw > p.First.PeakKw));
        Assert.Empty(calm.Limits);

        var fast = engine.StudyGrowth(new(Years: 10, GrowthPercent: 7), [new(model.BusById("Z17").Index, 1500, 2, "punionica")]);
        Assert.Equal((1, 1500.0), (fast.Known, fast.KnownKw));
        Assert.NotEmpty(fast.Future);
        Assert.All(fast.Limits, l =>
        {
            Assert.True(GrowthStudy.Over(l.Kind, l.ValueThen));
            Assert.InRange(l.Year, 2027, 2036);
            Assert.True(l.Kind == GrowthLimitKind.Voltage ? l.ValueLast <= l.ValueThen : l.ValueLast >= l.ValueThen);
            Assert.Equal(GrowthStudy.Proposal(l.Kind), l.Proposal);
        });
        Assert.Equal(fast.Limits.OrderBy(l => l.Year).Select(l => l.Year), fast.Limits.Select(l => l.Year));
        // The last year counts everything that is over its limit then.
        Assert.Equal(fast.Limits.Count(l => GrowthStudy.Over(l.Kind, l.ValueLast)), fast.Years[^1].Limits);
        Assert.Contains(fast.Limits, l => l.Feeder == "Z1");
    }

    [Fact]
    public void Voltage_regulators_come_through_CIM_as_transformers_of_the_same_voltage()
    {
        var plain = SampleGrid.Create();
        var model = plain.WithVoltageControl([new Capacitor(0, "K1", plain.BusById("Z17").Index, 600, Switched: true)],
            [new LineRegulator(0, "REG1", plain.BranchById("Z13-Z14").Index, 1.02, 10, 16), new LineRegulator(1, "REG2", plain.BranchById("I23-I24").Index, 0.99, 7.5, 8)]);
        var zip = CimWriter.Export(model, Evening);
        var cim = CimNetwork.Import([("mreža.zip", new MemoryStream(zip))], "izvoz").Result;
        Assert.Empty(cim.Errors);
        var back = cim.Model!;
        Assert.Equal((plain.Buses.Count, plain.Branches.Count), (back.Buses.Count, back.Branches.Count));
        Assert.Equal(["REG1 Z13-Z14 1.02 10 16", "REG2 I23-I24 0.99 7.5 8"],
            back.Regulators.OrderBy(r => r.Id).Select(r => FormattableString.Invariant($"{r.Id} {back.Branches[r.Branch].Id} {r.TargetPu:0.###} {r.RangePercent:0.###} {r.Steps}")));
        Assert.Single(back.Capacitors);
        var (before, after) = (new GridEngine(model, Evening, warmUp: false).Snapshot.Flow, new GridEngine(back, Evening, warmUp: false).Snapshot.Flow);
        Assert.Equal(before.VoltagePu[model.BusById("Z15").Index], after.VoltagePu[back.BusById("Z15").Index], 4);
        Assert.Empty(CimNetwork.Import([("mreža.zip", new MemoryStream(CimWriter.Export(plain, Evening)))], "izvoz").Result.Model!.Regulators);
    }
}

/// <summary>The same in the application: saved N-1, the pages, and unauthorised consumption.</summary>
public sealed class NetworkPlanningAppTests : AppTest
{
    [Fact]
    public async Task N1_is_kept_in_the_database_and_read_after_a_restart()
    {
        var app = Start();
        var engine = app.Services.GetRequiredService<GridHost>().Current;
        var checks = app.Services.GetRequiredService<ContingencyChecks>();
        Assert.True(checks.Start(engine, ContingencyChecks.Nightly).Ok);
        await checks.Last;
        var (result, old) = checks.Latest(engine);
        Assert.False(old);
        Assert.NotEmpty(result!.Supply);
        // The first nightly check has nothing to compare with: everything without a reserve is an alarm.
        Assert.Contains(engine.Snapshot.Alarms, a => a.Active && a.Key == $"{GridEngine.StudyPrefix}n1:Z1");

        var fresh = new ContingencyChecks(app.Services.GetRequiredService<GridHost>(), app.Services.GetRequiredService<IDbContextFactory<DmsDb>>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ContingencyChecks>.Instance);
        var (read, readOld) = fresh.Latest(engine);
        Assert.False(readOld);
        Assert.Equal((result.Faults.Count, result.Supply.Count, result.From), (read!.Faults.Count, read.Supply.Count, read.From));
        Assert.Equal(result.Supply.Select(s => (s.Element, s.WaitCrew, s.SupplyLoading)), read.Supply.Select(s => (s.Element, s.WaitCrew, s.SupplyLoading)));
        Assert.Equal(ContingencyChecks.Nightly, fresh.MadeBy(engine));
        Assert.False(fresh.Due(engine, 25, 26));
    }

    [Fact]
    public async Task Points_whose_use_drops_or_whose_meter_was_opened_go_to_a_check_on_site()
    {
        var app = Start();
        var engine = app.Services.GetRequiredService<GridHost>().Current;
        var database = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        var viewer = new MeterCheckDesk(await WebTests.SignInAsync(app, "citalac", Roles.Viewer), app.Services.GetRequiredService<GridHost>(), engine, database,
            app.Services.CreateScope().ServiceProvider.GetRequiredService<WorkOrders>());
        Assert.False((await viewer.ProbeAsync()).Ok);
        Assert.Equal(0, (await viewer.ViewAsync())!.Meters);

        using var scope = app.Services.CreateScope();
        var guard = await WebTests.SignInAsync(app, "ana", Roles.Dispatcher);
        var orders = new WorkOrders(guard, app.Services.GetRequiredService<GridHost>(), engine, app.Services.GetRequiredService<WorkFeed>(), database);
        var desk = new MeterCheckDesk(guard, app.Services.GetRequiredService<GridHost>(), engine, database, orders);
        Assert.True((await desk.ProbeAsync()).Ok);
        var view = (await desk.ViewAsync())!;
        Assert.True(view.Probe);
        Assert.True(view.Meters > 100);
        Assert.Contains(view.Suspects, s => s.Reasons.Any(r => r.StartsWith("brojilo skoro stoji")));
        Assert.Contains(view.Suspects, s => s.Reasons.Any(r => r.StartsWith("potrošnja pala")) && s.Relative < MeterChecks.Drop);
        Assert.Contains(view.Suspects, s => s.Tampers == 1);
        // Steady points that only follow the season are not on the list.
        Assert.True(view.Suspects.Count < view.Meters / 4);

        var first = view.Suspects[0];
        var sent = await desk.SendAsync(first);
        Assert.True(sent.Ok, sent.Message);
        var again = (await desk.ViewAsync())!.Suspects.Single(s => s.Number == first.Number);
        Assert.NotNull(again.Sent);
        Assert.False((await desk.SendAsync(again)).Ok);
        await using (var db = await database.CreateDbContextAsync())
        {
            var order = await db.Orders.SingleAsync(o => o.Id == again.Sent);
            Assert.Equal((OrderKind.Inspection, first.Station.Id), (order.Kind, order.Element));
            Assert.Contains(first.Number, order.Title);
        }
        Assert.True((await desk.ClearProbeAsync()).Ok);
        Assert.Equal(0, (await desk.ViewAsync())!.Meters);
    }

    [Fact]
    public async Task Registers_of_a_meter_become_its_energy_by_day()
    {
        var app = Start();
        var database = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        await using var db = await database.CreateDbContextAsync();
        db.MeteringPoints.Add(new() { Number = "M-1", Station = "Z13" });
        await db.SaveChangesAsync();
        var start = new DateTime(2026, 12, 1);
        await MeterReadings.AddAsync(db, [("M-1", start, 1000), ("M-1", start.AddDays(1), 1010), ("M-1", start.AddDays(2), 1030)]);
        var days = await db.MeterDays.AsNoTracking().Where(d => d.Number == "M-1").OrderBy(d => d.Day).ToListAsync();
        Assert.Equal([start, start.AddDays(1)], days.Select(d => d.Day));
        Assert.Equal([10, 20], days.Select(d => Math.Round(d.Kwh, 6)));
        Assert.All(days, d => Assert.Equal(("Z13", false), (d.Station, d.Probe)));
    }

    [Fact]
    public async Task Pages_of_planning_open_for_a_viewer()
    {
        var app = Start();
        var engine = app.Services.GetRequiredService<GridHost>().Current;
        var growth = new GrowthDesk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), app.Services.GetRequiredService<GridHost>(), engine,
            app.Services.GetRequiredService<GrowthPlans>(), app.Services.GetRequiredService<IDbContextFactory<DmsDb>>());
        Assert.False((await growth.RunAsync(new(Years: 0), false)).Ok);
        Assert.True((await growth.RunAsync(new(Years: 10, GrowthPercent: 15), false)).Ok);
        Assert.NotNull(app.Services.GetRequiredService<GrowthPlans>().Fresh(engine));

        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "citalac", Roles.Viewer, password: password);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "citalac", password)).StatusCode);
        Assert.Contains("Gde postaviti nove daljinske aparate", WebUtility.HtmlDecode(await client.GetStringAsync("/n-1/aparati")));
        var plan = WebUtility.HtmlDecode(await client.GetStringAsync("/razvoj"));
        Assert.Contains("Šta i kada treba pojačati", plan);
        Assert.Contains("Moguća neovlašćena potrošnja", WebUtility.HtmlDecode(await client.GetStringAsync("/brojila/kontrola")));
        var investment = WebUtility.HtmlDecode(await client.GetStringAsync("/oprema/ulaganja"));
        Assert.Contains("Razvoj mreže", investment);
        Assert.Contains("Izvodi bez rezerve (N-1)", investment);
    }
}

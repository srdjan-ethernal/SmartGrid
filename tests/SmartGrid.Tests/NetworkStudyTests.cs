using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>N-1, balancing the feeders, state estimation and capacitors in CIM, without the application.</summary>
public sealed class NetworkStudyTests
{
    private static readonly DateTime Evening = new(2026, 12, 18, 18, 0, 0);

    internal static GridModel Scaled(GridModel model, Func<Bus, bool> which, double factor) =>
        model.WithBuses([.. model.Buses.Select(b => which(b) ? b with { PeakKw = b.PeakKw * factor } : b)]);

    [Fact]
    public void N1_finds_every_section_and_tells_remote_crew_and_no_reserve_apart()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening, warmUp: false);
        var result = engine.StudyContingencies();
        var sections = ContingencyStudy.Sections(model, Topology.Trace(model, model.NormalState()));
        Assert.Equal(sections.Count, result.Faults.Count);
        Assert.Equal(model.Buses.Count(b => !b.IsSource) + model.Branches.Count(b => !b.Coupler), sections.Sum(s => s.Nodes.Count));
        Assert.Equal(model.Feeders.Select(f => f.Id).Order(), result.Feeders.Select(f => f.Id).Order());

        // A fault in Pijaca: the breaker trips, the rest of the feeder gets supply back by remote control.
        var z13 = result.Faults.Single(f => f.Stations.SequenceEqual(["Z13"]));
        Assert.Equal((ContingencyOutcome.Remote, 0, 0), (z13.Outcome, z13.WaitRemote, z13.WaitCrew));
        Assert.Equal(model.BusById("Z13").Customers, z13.CustomersInSection);
        Assert.True(z13.CustomersOff > z13.CustomersInSection);
        Assert.Contains(result.Faults, f => f.Outcome == ContingencyOutcome.Crew && f.WaitRemote > 0 && f.WaitCrew == 0);
        // Behind Stadion there is no open point to another feeder.
        var z22 = result.Faults.Single(f => f.Stations.SequenceEqual(["Z22"]));
        Assert.Equal((ContingencyOutcome.Lost, false), (z22.Outcome, z22.Limited));
        Assert.True(z22.KwCrew > 0);
        // More demand leaves more customers waiting.
        var heavy = new GridEngine(Scaled(model, b => b.Id.StartsWith('Z'), 2.2), Evening, warmUp: false).StudyContingencies();
        Assert.True(heavy.Faults.Count(f => f.Outcome == ContingencyOutcome.Lost) > result.Faults.Count(f => f.Outcome == ContingencyOutcome.Lost));
        Assert.Contains(heavy.Faults, f => f is { Outcome: ContingencyOutcome.Lost, Limited: true });
    }

    [Fact]
    public void Balancing_moves_load_from_the_busier_feeder_and_keeps_the_limits()
    {
        var model = Scaled(SampleGrid.Create(), b => b.Id.StartsWith("Z1"), 1.8);
        var engine = new GridEngine(model, Evening, warmUp: false);
        var balance = engine.StudyLosses(new(Goal: LossGoal.Balance, LeastPercent: 1));
        Assert.Equal(LossGoal.Balance, balance.Goal);
        var first = balance.Changes[0];
        Assert.Equal("Z1", first.From);
        Assert.NotEqual("Z1", first.To);
        Assert.All(balance.Changes, c =>
        {
            Assert.True(c.HeadPeak!.Value.After < c.HeadPeak.Value.Before - 1);
            Assert.True(c.Loading <= Math.Max(LossStudy.MaxLoadingPercent, c.LoadingBefore) + 1e-9);
        });
        Assert.True(first.Loading < first.LoadingBefore);
        // The goal of lower losses stays as it was.
        Assert.All(engine.StudyLosses(new()).Changes, c => Assert.True(c.SavedKwh > 0));
        Assert.Equal(LossGoal.Losses, engine.StudyLosses(new()).Goal);
    }

    [Fact]
    public void Estimation_reproduces_exact_measurements_and_finds_the_wrong_one()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening, warmUp: false);
        var s = engine.Snapshot;
        var z1 = model.Feeders.Single(f => f.Id == "Z1");
        var branch = model.Branches.Single(b => b.Id == "Z13-Z14").Index;
        var exact = new List<Measurement>
        {
            new(MeasurementKind.Power, z1.Index, s.Flow.FeederKw[z1.Index]),
            new(MeasurementKind.Current, branch, s.Flow.CurrentA[branch]),
            new(MeasurementKind.Voltage, model.BusById("Z15").Index, s.Flow.VoltagePu[model.BusById("Z15").Index] * model.NominalKv),
        };
        var good = engine.EstimateState(measurements: exact).Estimate;
        Assert.True(good.Converged);
        Assert.All(good.Checks, c => Assert.True(Math.Abs(c.Deviation) < 1, $"{c.Place} {c.Deviation}"));
        Assert.Equal(MeasurementFinding.Good, Assert.Single(good.Checks, c => c.Measurement.Kind == MeasurementKind.Current).Finding);
        Assert.Equal(2, good.Zones.Count);
        Assert.InRange(good.Covered, 0.2, 0.5); // feeder Z1 only

        // A current transformer of another ratio: the zone behind it would need a demand that the rest does not allow.
        var wrong = exact.Select(m => m.Kind == MeasurementKind.Current ? m with { Value = m.Value * 1.6 } : m)
            .Append(new(MeasurementKind.Current, model.Branches.Single(b => b.Id == "Z12-Z13").Index, s.Flow.CurrentA[model.Branches.Single(b => b.Id == "Z12-Z13").Index])).ToList();
        var bad = engine.EstimateState(measurements: wrong).Estimate;
        var suspect = Assert.Single(bad.Checks, c => c.Finding == MeasurementFinding.Suspect);
        Assert.Equal(branch, suspect.Measurement.Element);
        Assert.InRange(suspect.Estimated!.Value, s.Flow.CurrentA[branch] * 0.95, s.Flow.CurrentA[branch] * 1.05);

        // A voltage that does not fit is reported, and it does not move any demand.
        var high = exact.Select(m => m.Kind == MeasurementKind.Voltage ? m with { Value = m.Value * 1.06 } : m).ToList();
        var voltage = engine.EstimateState(measurements: high).Estimate;
        var check = Assert.Single(voltage.Checks, c => c.Measurement.Kind == MeasurementKind.Voltage);
        Assert.Contains("napon se ne slaže", check.Why);
        Assert.Equal(good.DemandKw, voltage.DemandKw);

        // Without equipment the simulation makes its own measurements, with one wrong current, and it is found.
        var (probe, isProbe) = engine.EstimateState();
        Assert.True(isProbe);
        Assert.Single(probe.Checks, c => c.Finding == MeasurementFinding.Suspect && c.Measurement.Kind == MeasurementKind.Current);
        Assert.All(probe.Zones.Where(z => z.Buses.Count > 0), z => Assert.InRange(z.Scale, 0.8, 1.25));

        // Meters say a station uses twice as much: the estimate starts from that.
        var scale = model.Buses.Select(b => b.Id == "Z16" ? 2.0 : 1.0).ToArray();
        var metered = engine.EstimateState(scale, []).Estimate;
        Assert.Equal(metered.ModelKw[model.BusById("Z16").Index], 2 * good.ModelKw[model.BusById("Z16").Index], 6);
        Assert.Equal(0, metered.Covered);
    }

    [Fact]
    public void Health_index_starts_from_age_trusts_a_recent_rating_and_takes_off_for_faults_loading_and_repairs()
    {
        var today = new DateOnly(2026, 12, 18);
        Assert.Null(AssetRules.Health(new(null, null, 40, null, null, 0, null), today));
        Assert.Equal(100, AssetRules.Health(new(today, null, 40, null, null, 0, null), today)!.Index);
        Assert.Equal(30, AssetRules.Health(new(today.AddYears(-40), null, 40, null, null, 0, null), today)!.Index);
        var old = AssetRules.Health(new(today.AddYears(-46), null, 40, null, null, 0, null), today)!;
        Assert.Equal(24, old.Index);
        Assert.Equal("kritično", old.Text);
        // Rated 5 two years ago: somebody has seen it.
        Assert.Equal(70, AssetRules.Health(new(today.AddYears(-46), null, 40, 5, today.AddYears(-2), 0, null), today)!.Index);
        // A rating from seven years ago no longer counts.
        Assert.Equal(24, AssetRules.Health(new(today.AddYears(-46), null, 40, 5, today.AddYears(-7), 0, null), today)!.Index);
        var worn = AssetRules.Health(new(today.AddYears(-10), null, 40, null, null, 2, null), today, loadingPercent: 100, openRepair: true)!;
        Assert.Equal(83 - 24 - 10 - 10, worn.Index);
        Assert.Equal(4, worn.Parts.Count);
        Assert.Equal(0, AssetRules.Health(new(today.AddYears(-60), null, 40, null, null, 5, null), today)!.Index);
        Assert.Equal(83, AssetRules.Assess(new(today.AddYears(-10), null, 40, null, null, 0, 50), today).Health!.Index);
    }

    [Fact]
    public void Capacitor_banks_come_through_CIM()
    {
        var plain = SampleGrid.Create();
        var model = plain.WithVoltageControl(
            [new Capacitor(0, "K1", plain.BusById("Z17").Index, 600, Switched: true), new Capacitor(1, "K2", plain.BusById("Z13").Index, 300)], []);
        var cim = CimNetwork.Import([("mreža.zip", new MemoryStream(CimWriter.Export(model, Evening)))], "izvoz").Result;
        Assert.Empty(cim.Errors);
        var back = cim.Model!;
        Assert.Equal(["K1 Z17 600 True", "K2 Z13 300 False"],
            back.Capacitors.OrderBy(c => c.Id).Select(c => $"{c.Id} {back.Buses[c.Bus].Id} {c.Kvar:0} {c.Switched}"));
        Assert.Empty(CimNetwork.Import([("mreža.zip", new MemoryStream(CimWriter.Export(plain, Evening)))], "izvoz").Result.Model!.Capacitors);
    }
}

/// <summary>The same in the application: who starts N-1, the plan of investments and the pages.</summary>
public sealed class NetworkStudyAppTests : AppTest
{
    [Fact]
    public async Task N1_runs_in_the_background_and_its_weak_feeders_and_old_equipment_reach_the_plan()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var engine = host.Current;
        var checks = app.Services.GetRequiredService<ContingencyChecks>();
        Assert.False((await new ContingencyDesk(await WebTests.SignInAsync(app, "gost", Roles.Viewer), engine, checks).StartAsync()).Ok);
        var desk = new ContingencyDesk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), engine, checks);
        Assert.True((await desk.StartAsync()).Ok);
        for (var i = 0; i < 600 && (await desk.ViewAsync()).Progress is not null; i++) await Task.Delay(100);
        var (result, old, progress) = await desk.ViewAsync();
        Assert.Null(progress);
        Assert.False(old);
        Assert.NotEmpty(result!.Faults);
        Assert.Same(result, checks.Fresh(engine));

        var today = AssetReports.Today(engine);
        var database = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        await using (var db = await database.CreateDbContextAsync())
        {
            db.Assets.Add(new AssetRow { Scope = engine.Scope, Code = "K-46", Kind = AssetKind.Cable, Status = AssetStatus.InService, Name = "Vod Z14-Z15", Element = "Z14-Z15", InstalledOn = today.AddYears(-46) });
            await db.SaveChangesAsync();
        }
        var plan = await InvestmentPlan.CreateAsync(engine, app.Services.GetRequiredService<AssetReports>(), app.Services.GetRequiredService<OutageReports>(), OperatingMode.Simulation, result);
        var cable = plan.Places.Single(p => p.Element.Id == "Z14-Z15");
        // Only poor by the rules of the condition, but its health puts it among the replacements.
        Assert.Equal((AssetCondition.Poor, InvestmentProposal.Replace, 0), (cable.Assessment.Condition, cable.Proposal, cable.Faults));
        Assert.InRange(cable.Health!.Index, 0, AssetHealth.Poor - 1);
        Assert.Equal(result.Feeders.Where(f => f.Lost > 0).Select(f => f.Id), plan.Weak!.Select(f => f.Id));
        Assert.Null((await InvestmentPlan.CreateAsync(engine, app.Services.GetRequiredService<AssetReports>(), app.Services.GetRequiredService<OutageReports>(), OperatingMode.Simulation)).Weak);

        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "citalac", Roles.Viewer, password: password);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "citalac", password)).StatusCode);
        var n1 = WebUtility.HtmlDecode(await client.GetStringAsync("/n-1"));
        Assert.Contains("Provera N-1", n1);
        Assert.Contains("Po izvodu", n1);
        Assert.Contains("Procena stanja mreže", WebUtility.HtmlDecode(await client.GetStringAsync("/procena")));
        var investment = WebUtility.HtmlDecode(await client.GetStringAsync("/oprema/ulaganja"));
        Assert.Contains("Izvodi bez rezerve (N-1)", investment);
        Assert.Contains("Indeks stanja", investment);
        Assert.Contains("Izvodi bez rezerve (N-1)", WebUtility.HtmlDecode(await client.GetStringAsync("/uprava")));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/oprema/ulaganja.xlsx")).StatusCode);
    }
}

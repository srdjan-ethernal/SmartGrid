using ClosedXML.Excel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

public sealed class AssetRulesTests
{
    private static readonly DateOnly Today = new(2026, 6, 15);

    private static AssetAssessment Assess(int? age = null, int? life = 40, int? rating = null, int ratedYearsAgo = 1, int failures = 0, int? customers = 500) =>
        AssetRules.Assess(new(age is { } a ? Today.AddYears(-a) : null, null, life, rating, rating is null ? null : Today.AddYears(-ratedYearsAgo), failures, customers), Today);

    [Fact]
    public void Nothing_known_is_not_good()
    {
        Assert.Equal((AssetCondition.Unknown, AssetRisk.Unknown), (Assess().Condition, Assess().Risk));
        Assert.Equal(AssetCondition.Unknown, Assess(age: 10, life: null).Condition);
        Assert.Equal(AssetRisk.Unknown, Assess(age: 10, customers: null).Risk);
    }

    [Theory]
    [InlineData(10, null, 0, AssetCondition.Good)]
    [InlineData(30, null, 0, AssetCondition.Fair)]
    [InlineData(45, null, 0, AssetCondition.Poor)]
    [InlineData(45, 5, 0, AssetCondition.Fair)] // somebody has looked at it
    [InlineData(10, 1, 0, AssetCondition.Critical)] // the worst decides
    [InlineData(10, 2, 0, AssetCondition.Poor)]
    [InlineData(10, 5, 1, AssetCondition.Fair)]
    [InlineData(10, 5, 2, AssetCondition.Poor)]
    [InlineData(10, 5, 3, AssetCondition.Critical)]
    [InlineData(null, 4, 0, AssetCondition.Good)]
    public void Worst_fact_decides(int? age, int? rating, int failures, AssetCondition expected) =>
        Assert.Equal(expected, Assess(age, rating: rating, failures: failures).Condition);

    [Fact]
    public void Old_rating_no_longer_counts()
    {
        Assert.Equal(AssetCondition.Critical, Assess(age: 10, rating: 1, ratedYearsAgo: 5).Condition);
        var expired = Assess(age: 10, rating: 1, ratedYearsAgo: 6);
        Assert.Equal(AssetCondition.Good, expired.Condition);
        Assert.Contains(expired.Reasons, r => r.Contains("više se ne računa"));
    }

    [Fact]
    public void Risk_grows_with_condition_and_with_impact()
    {
        AssetCondition[] conditions = [AssetCondition.Good, AssetCondition.Fair, AssetCondition.Poor, AssetCondition.Critical];
        AssetImpact[] impacts = [AssetImpact.Small, AssetImpact.Medium, AssetImpact.Large];
        foreach (var i in impacts)
            foreach (var (a, b) in conditions.Zip(conditions.Skip(1))) Assert.True(AssetRules.Risk(a, i) <= AssetRules.Risk(b, i));
        foreach (var c in conditions)
            foreach (var (a, b) in impacts.Zip(impacts.Skip(1))) Assert.True(AssetRules.Risk(c, a) <= AssetRules.Risk(c, b));
        Assert.Equal(AssetRisk.VeryHigh, AssetRules.Risk(AssetCondition.Critical, AssetImpact.Large));
        Assert.Equal(AssetRisk.Low, AssetRules.Risk(AssetCondition.Good, AssetImpact.Large));
    }

    [Fact]
    public void Job_is_due_after_the_last_record_or_on_the_first_date()
    {
        var first = new DateOnly(2026, 9, 1);
        Assert.Equal(new(2027, 2, 28), AssetRules.Due(12, new(2026, 2, 28), null, first));
        Assert.Equal(first, AssetRules.Due(12, null, null, first));
        Assert.Equal(first, AssetRules.Due(12, null, new(1990, 1, 1), first));
        Assert.Equal(new(2027, 5, 1), AssetRules.Due(12, null, new(2026, 5, 1), first));
    }

    [Fact]
    public void Customers_through_an_element_follow_the_normal_state()
    {
        var model = SampleGrid.Create();
        var through = AssetRules.CustomersThrough(model);
        int Of(params string[] stations) => stations.Sum(s => model.BusById(s).Customers);
        Assert.Equal(Of("Z16", "Z17"), through["Z13-Z16"]);
        Assert.Equal(Of("Z17"), through["Z17"]);
        Assert.Equal(Of("Z16", "Z17"), through["z13/z16"]);
        Assert.Equal(0, through["Z17-I17"]); // normally open
        Assert.Equal(model.TotalCustomers, through["TSZ"] + through["TSI"]);
        // The same as what planning of work says, for everything that can be switched off.
        foreach (var b in model.Branches)
            Assert.Equal(GridElement.Find(model, b.Id)!.Affected(model).Sum(s => s.Customers), through[b.Id]);
    }

    [Fact]
    public void Index_agrees_with_the_search()
    {
        var model = SampleGrid.Create();
        var index = GridElement.ByIdentifier(model);
        Assert.All(index, p => Assert.Equal(GridElement.Find(model, p.Key), p.Value));
        Assert.Equal(model.Buses.Count + model.Branches.Count + model.Switches.Count(s => s.IsOperable), index.Count);
    }
}

/// <summary>The equipment against a real database.</summary>
public sealed class AssetTests : AppTest
{
    private sealed record Desk(GridEngine Engine, AssetDesk Assets, AssetReports Reports, WorkOrders Orders, IDbContextFactory<DmsDb> Database, WebApplicationFactory<Program> App)
    {
        public DateOnly Today => AssetReports.Today(Engine);
        public Task<AssetBook> BookAsync() => Reports.ReadAsync(Engine);
        public async Task<AssetView> FindAsync(int id) => (await Reports.FindAsync(Engine, id))!;
        public async Task<AssetRow> OfAsync(string element, AssetKind kind) => (await BookAsync()).Assets.First(v => v.Asset.Element == element && v.Asset.Kind == kind).Asset;
    }

    private static async Task<Desk> OpenAsync(WebApplicationFactory<Program> app, string user = "ana", string role = Roles.Administrator)
    {
        var services = app.Services;
        var guard = await WebTests.SignInAsync(app, user, role);
        var (host, feed, database, reports) = (services.GetRequiredService<GridHost>(), services.GetRequiredService<WorkFeed>(),
            services.GetRequiredService<IDbContextFactory<DmsDb>>(), services.GetRequiredService<AssetReports>());
        var orders = new WorkOrders(guard, host, host.Current, feed, database);
        host.Current.SetClock(false, 1, "test");
        return new(host.Current, new(guard, host, host.Current, feed, reports, orders, database), reports, orders, database, app);
    }

    private static async Task FinishAsync(Desk desk, int order, int? rating)
    {
        await desk.Orders.SaveCrewAsync(0, $"Ekipa {order}", "", "", true);
        Assert.True((await desk.Orders.AssignAsync(order, (await desk.Orders.CrewsAsync()).First(c => c.Name == $"Ekipa {order}").Id)).Ok);
        Assert.True((await desk.Orders.StartAsync(order)).Ok);
        Assert.False((await desk.Orders.FinishAsync(order, "Pregledano", 2, 6)).Ok);
        Assert.True((await desk.Orders.FinishAsync(order, "Pregledano", 2, rating)).Ok);
    }

    [Fact]
    public async Task Repeated_faults_become_a_proposal_and_an_order_for_the_equipment()
    {
        var app = Start();
        var desk = await OpenAsync(app, "ana", Roles.Dispatcher);
        Assert.True((await (await OpenAsync(app, "admin", Roles.Administrator)).Assets.AddMissingAsync()).Ok);
        var now = desk.Engine.Snapshot.Time;
        OutageRow Fault(int daysAgo, OutageCause cause, string? section, string? station = null, bool force = false) => new()
        {
            Key = Guid.NewGuid(), Scope = desk.Engine.Scope, Origin = station is null ? OutageOrigin.Trip : OutageOrigin.Reported, Cause = cause, ForceMajeure = force,
            Section = section, StartedAt = now.AddDays(-daysAgo), EndedAt = now.AddDays(-daysAgo).AddHours(1),
            Stations = [new() { Station = station ?? "Z14", Customers = 10, From = now.AddDays(-daysAgo), To = now.AddDays(-daysAgo).AddHours(1) }],
        };
        await using (var db = await desk.Database.CreateDbContextAsync())
        {
            db.Outages.AddRange(
                Fault(10, OutageCause.Equipment, "Z13-Z14"), Fault(200, OutageCause.Unknown, "Z13-Z14"), Fault(900, OutageCause.Overload, "Z13-Z14"),
                Fault(30, OutageCause.Vegetation, "Z13-Z14"),                                           // not the equipment's fault
                Fault(20, OutageCause.Unknown, null, "Z15"), Fault(400, OutageCause.Equipment, null, "Z15"), // low voltage, at the station
                Fault(5, OutageCause.Equipment, "Z11-Z12"), Fault(50, OutageCause.Equipment, "Z11-Z12", force: true),
                Fault(3000, OutageCause.Equipment, "Z11-Z12"));                                          // too long ago
            await db.SaveChangesAsync();
        }

        var repeated = await desk.Reports.RepeatedAsync(desk.Engine);
        Assert.Equal(["Z13-Z14", "Z15"], repeated.Select(r => r.Element.Id));
        var (cable, station) = (repeated[0], repeated[1]);
        Assert.Equal(3, cable.Faults.Count);
        Assert.True(cable.Replace);
        Assert.Equal("Zamena ili rekonstrukcija", cable.Proposal);
        Assert.Contains(cable.Assets, v => v.Asset.Kind == AssetKind.Cable);
        Assert.False(station.Replace);
        Assert.Equal(OrderKind.Inspection, station.Kind);

        var opened = await desk.Assets.OpenRepeatedAsync("Z15");
        Assert.True(opened.Ok, opened.Message);
        var order = (await desk.Reports.RepeatedAsync(desk.Engine)).Single(r => r.Element.Id == "Z15").Order!.Value;
        var row = (await desk.Orders.FindAsync(order))!;
        Assert.Equal((OrderKind.Inspection, "Z15"), (row.Kind, row.Element));
        Assert.Contains("Kvarova u poslednjih 5 godina: 2", row.Description);
        Assert.Contains("već otvoren", (await desk.Assets.OpenRepeatedAsync("Z15")).Message);
        Assert.False((await desk.Assets.OpenRepeatedAsync("Z11-Z12")).Ok);

        var viewer = await OpenAsync(app, "gost", Roles.Viewer);
        Assert.False((await viewer.Assets.OpenRepeatedAsync("Z13-Z14")).Ok);
    }

    [Fact]
    public async Task The_investment_plan_ranks_places_by_risk_and_the_minutes_their_faults_cost()
    {
        var app = Start();
        var desk = await OpenAsync(app, "admin", Roles.Administrator);
        Assert.True((await desk.Assets.AddMissingAsync()).Ok);
        var now = desk.Engine.Snapshot.Time;
        OutageRow Fault(int daysAgo, OutageCause cause, string section, int customers, int minutes) => new()
        {
            Key = Guid.NewGuid(), Scope = desk.Engine.Scope, Origin = OutageOrigin.Trip, Cause = cause, Section = section,
            StartedAt = now.AddDays(-daysAgo), EndedAt = now.AddDays(-daysAgo).AddMinutes(minutes),
            Stations = [new() { Station = "Z14", Customers = customers, From = now.AddDays(-daysAgo), To = now.AddDays(-daysAgo).AddMinutes(minutes) }],
        };
        await using (var db = await desk.Database.CreateDbContextAsync())
        {
            db.Outages.AddRange(
                Fault(10, OutageCause.Equipment, "Z13-Z14", 100, 60), Fault(200, OutageCause.Unknown, "Z13-Z14", 100, 60), Fault(900, OutageCause.Overload, "Z13-Z14", 100, 60),
                Fault(20, OutageCause.Equipment, "Z11-Z12", 500, 30),
                Fault(30, OutageCause.Vegetation, "Z15-Z16", 900, 600));                       // the weather, not the equipment
            await db.SaveChangesAsync();
        }

        var plan = await InvestmentPlan.CreateAsync(desk.Engine, desk.Reports, app.Services.GetRequiredService<OutageReports>(), OperatingMode.Simulation);
        var first = plan.Places[0];
        Assert.Equal(("Z13-Z14", 3, InvestmentProposal.Replace, AssetCondition.Critical), (first.Element.Id, first.Faults, first.Proposal, first.Assessment.Condition));
        Assert.Equal(3 * 100 * 60 / 5.0 / plan.TotalCustomers, first.Saidi, 6);
        Assert.NotEmpty(first.Assets);
        var single = plan.Places.Single(p => p.Element.Id == "Z11-Z12");
        Assert.Equal((1, InvestmentProposal.Watch), (single.Faults, single.Proposal));
        Assert.Null(single.Order); // no open order there: not „Nalog 0“
        Assert.DoesNotContain(plan.Places, p => p.Element.Id == "Z15-Z16");
        Assert.Contains("Mesta na spisku", plan.Summary);
        Assert.Equal(plan.Places.Take(InvestmentPlan.Top).Sum(p => p.Saidi), plan.TopSaidi, 9);

        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "gost", Roles.Viewer, password: password);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(System.Net.HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "gost", password)).StatusCode);
        var page = System.Net.WebUtility.HtmlDecode(await client.GetStringAsync("/oprema/ulaganja"));
        Assert.Contains("Plan ulaganja u mrežu", page);
        Assert.Contains("Zamena ili rekonstrukcija", page);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/oprema/ulaganja.xlsx")).StatusCode);
        var word = await client.GetAsync("/oprema/ulaganja.docx");
        Assert.Equal("application/vnd.openxmlformats-officedocument.wordprocessingml.document", word.Content.Headers.ContentType?.MediaType);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.GetAsync("/oprema/ulaganja.pdf")).StatusCode);
    }

    [Fact]
    public async Task Network_fills_the_register_without_inventing_anything()
    {
        var desk = await OpenAsync(Start());
        var model = desk.Engine.Model;
        var expected = model.Substations.Count + model.Buses.Count(b => !b.IsSource) + model.Branches.Count + model.Switches.Count(s => s.IsOperable);
        Assert.Equal(expected, (await desk.BookAsync()).Missing.Count);
        Assert.True((await desk.Assets.AddMissingAsync()).Ok);
        var book = await desk.BookAsync();
        Assert.Equal((expected, 0), (book.Assets.Count, book.Missing.Count));
        Assert.False((await desk.Assets.AddMissingAsync()).Ok);
        Assert.All(book.Assets, v => Assert.Null(v.Asset.YearMade));
        Assert.All(book.Assets, v => Assert.Equal(AssetCondition.Unknown, v.Assessment.Condition));
        var cable = await desk.OfAsync("Z12-Z13", AssetKind.Cable);
        Assert.Equal((0.5, "XHE 49-A 3×(1×150)", 300), (cable.LengthKm, cable.Type, cable.RatedValue));
        Assert.Equal(12500, (await desk.OfAsync("TSZ", AssetKind.PowerTransformer)).RatedValue);

        // What was removed by mistake is offered again.
        Assert.True((await desk.Assets.RemoveAsync(cable.Id)).Ok);
        Assert.Equal("Z12-Z13", Assert.Single((await desk.BookAsync()).Missing).Element);
    }

    [Fact]
    public async Task Open_pages_share_one_reading_until_something_changes()
    {
        var desk = await OpenAsync(Start());
        Assert.True((await desk.Assets.AddMissingAsync()).Ok);
        var first = await desk.Reports.ReadSharedAsync(desk.Engine);
        Assert.Same(first, await desk.Reports.ReadSharedAsync(desk.Engine));
        var cable = await desk.OfAsync("Z12-Z13", AssetKind.Cable);
        Assert.Equal(AssetCondition.Unknown, first.ConditionOf(cable.Id));
        Assert.True((await desk.Assets.RecordAsync(cable.Id, new() { Date = desk.Today, Kind = AssetRecordKind.Inspection, Text = "Pregled", Rating = 5 })).Ok);
        var second = await desk.Reports.ReadSharedAsync(desk.Engine);
        Assert.NotSame(first, second);
        Assert.NotEqual(AssetCondition.Unknown, second.ConditionOf(cable.Id));
        desk.Engine.Advance(TimeSpan.FromDays(1));
        Assert.NotSame(second, await desk.Reports.ReadSharedAsync(desk.Engine));
    }

    [Theory, InlineData(0, 0), InlineData(1, 0), InlineData(100, 0), InlineData(101, 1), InlineData(154068, 1540)]
    public void Last_page_holds_the_rest(int count, int last) => Assert.Equal(last, SmartGrid.Web.Components.Pager.Last(count, 100));

    [Fact]
    public async Task Wrong_data_is_refused()
    {
        var desk = await OpenAsync(Start());
        async Task Refused(AssetInput input) => Assert.False((await desk.Assets.AddAsync(input)).Ok, input.ToString());
        var tomorrow = desk.Today.AddDays(1);
        await Refused(new() { Element = "Z12-Z13" });
        await Refused(new() { Code = "K1", Element = "nema" });
        await Refused(new() { Code = "K1", Element = "Z12" }); // a cable is not in a station
        await Refused(new() { Code = "K1" });
        await Refused(new() { Code = "T1", Kind = AssetKind.PowerTransformer, Element = "Z12" });
        await Refused(new() { Code = "T1", Kind = AssetKind.DistributionTransformer, Element = "TSZ" });
        await Refused(new() { Code = "K1", Element = "Z12-Z13", InstalledOn = tomorrow });
        await Refused(new() { Code = "K1", Element = "Z12-Z13", YearMade = 2000, InstalledOn = new(1999, 1, 1) });
        await Refused(new() { Code = "K1", Element = "Z12-Z13", YearMade = desk.Today.Year + 1 });
        await Refused(new() { Code = "K1", Element = "Z12-Z13", LengthKm = -1 });
        await Refused(new() { Code = "K1", Element = "Z12-Z13", RatedValue = double.NaN });
        Assert.True((await desk.Assets.AddAsync(new() { Code = "K1", Element = "z12-z13" })).Ok);
        Assert.Equal("Z12-Z13", Assert.Single((await desk.BookAsync()).Assets).Asset.Element);
        await Refused(new() { Code = "k1", Element = "Z13-Z14" }); // the same number
        Assert.True((await desk.Assets.AddAsync(new() { Code = "K2", Element = "Z12-Z13" })).Ok); // two cables in one section
        Assert.True((await desk.Assets.AddAsync(new() { Code = "R1", Kind = AssetKind.LoadBreakSwitch, Element = "Z12/Z13" })).Ok);
        await Refused(new() { Code = "R2", Kind = AssetKind.LoadBreakSwitch, Element = "z12/z13" }); // one switch is one device
        Assert.True((await desk.Assets.AddAsync(new() { Code = "R2", Kind = AssetKind.LoadBreakSwitch, Status = AssetStatus.Reserve })).Ok);
    }

    [Fact]
    public async Task Replacement_retires_the_old_and_keeps_its_history()
    {
        var desk = await OpenAsync(Start());
        var old = (await desk.Assets.AddAsync(new() { Code = "R1", Kind = AssetKind.LoadBreakSwitch, Element = "Z12/Z13", InstalledOn = new(1990, 5, 1) })).Id;
        Assert.True((await desk.Assets.RecordAsync(old, new() { Date = desk.Today, Kind = AssetRecordKind.Inspection, Rating = 1, Text = "Zaglavljen" })).Ok);
        Assert.Equal(AssetCondition.Critical, (await desk.FindAsync(old)).Assessment.Condition);
        var input = new AssetInput { Code = "R2", Kind = AssetKind.LoadBreakSwitch, Element = "Z12/Z13" };
        Assert.False((await desk.Assets.AddAsync(input, old)).Ok); // since when
        input.InstalledOn = desk.Today;
        var order = (await desk.Orders.CreateAsync(new() { Title = "Zamena", AssetId = old })).Id;
        Assert.Contains($"{order}", (await desk.Assets.AddAsync(input, old)).Message);
        Assert.True((await desk.Orders.CancelAsync(order, "probno")).Ok);
        var next = (await desk.Assets.AddAsync(input, old)).Id;

        var (before, after) = (await desk.FindAsync(old), await desk.FindAsync(next));
        Assert.Equal((AssetStatus.Retired, desk.Today), (before.Asset.Status, before.Asset.RetiredOn));
        Assert.Equal((AssetStatus.InService, AssetCondition.Good), (after.Asset.Status, after.Assessment.Condition));
        Assert.Equal(old, (await desk.Reports.NeighboursAsync(after.Asset)).Before!.Id);
        Assert.Equal(next, (await desk.Reports.NeighboursAsync(before.Asset)).After!.Id);
        Assert.Contains(await desk.Reports.RecordsAsync(old), r => r.Text == "Zaglavljen");
        Assert.False((await desk.Assets.RemoveAsync(old)).Ok);
        Assert.False((await desk.Assets.AddAsync(input with { Code = "R3" }, old)).Ok); // already retired
        Assert.False((await desk.Orders.CreateAsync(new() { Title = "Pregled", AssetId = old })).Ok);
    }

    [Fact]
    public async Task Periodic_job_opens_one_order_and_finishing_it_moves_the_date()
    {
        var desk = await OpenAsync(Start());
        var id = (await desk.Assets.AddAsync(new() { Code = "S1", Kind = AssetKind.Station, Element = "Z12" })).Id;
        await desk.Assets.AddAsync(new() { Code = "S2", Kind = AssetKind.Station, Element = "Z13", Status = AssetStatus.OutOfService });
        var plan = (await desk.Assets.SavePlanAsync(new() { AssetKind = AssetKind.Station, Title = "Pregled TS", Months = 12, FirstDue = desk.Today.AddDays(-10) })).Id;
        var job = Assert.Single((await desk.BookAsync()).Jobs); // nothing for equipment out of service
        Assert.Equal((id, null, desk.Today.AddDays(-10)), (job.Asset.Id, job.LastDone, job.DueOn));

        Assert.True((await desk.Assets.OpenOrdersAsync([(id, plan)], null)).Ok);
        Assert.False((await desk.Assets.OpenOrdersAsync([(id, plan)], null)).Ok); // only one at a time
        var order = (await desk.FindAsync(id)).Jobs.Single().Order!.Value;
        var row = (await desk.Orders.FindAsync(order))!;
        Assert.Equal((OrderKind.Inspection, "Z12", "Pregled TS: S1"), (row.Kind, row.Element, row.Title));
        await FinishAsync(desk, order, 3);

        var view = await desk.FindAsync(id);
        Assert.Equal((desk.Today, desk.Today.AddMonths(12), null), (view.Jobs.Single().LastDone, view.Jobs.Single().DueOn, view.Jobs.Single().Order));
        Assert.Equal(AssetCondition.Fair, view.Assessment.Condition);
        var record = (await desk.Reports.RecordsAsync(id)).First(r => r.Kind == AssetRecordKind.Inspection);
        Assert.Equal((order, "Pregledano", 3), (record.OrderId, record.Text, record.Rating));

        // A withdrawn record stays visible, but nothing follows from it.
        Assert.True((await desk.Assets.WithdrawAsync(id, record.Id)).Ok);
        view = await desk.FindAsync(id);
        Assert.Equal((null, AssetCondition.Unknown), (view.Jobs.Single().LastDone, view.Assessment.Condition));
        Assert.Contains(await desk.Reports.RecordsAsync(id), r => r.Id == record.Id && r.WithdrawnBy == "ana");
        // Jobs of one kind of equipment cannot be moved to another.
        Assert.False((await desk.Assets.SavePlanAsync(new() { Id = plan, AssetKind = AssetKind.Cable, Title = "x", Months = 1, FirstDue = desk.Today })).Ok);
    }

    [Fact]
    public async Task Refused_order_does_not_stop_the_others()
    {
        var desk = await OpenAsync(Start());
        var inside = (await desk.Assets.AddAsync(new() { Code = "K1", Element = "Z12-Z13" })).Id;
        var elsewhere = (await desk.Assets.AddAsync(new() { Code = "K2", Location = "Magacinski krug" })).Id;
        var plan = (await desk.Assets.SavePlanAsync(new() { AssetKind = AssetKind.Cable, OrderKind = OrderKind.Maintenance, Title = "Ispitivanje", Months = 60, FirstDue = desk.Today, NeedsIsolation = true })).Id;
        var result = await desk.Assets.OpenOrdersAsync([(inside, plan), (elsewhere, plan)], null);
        Assert.False(result.Ok);
        Assert.Contains("Odbijeno: 1", result.Message);
        var order = Assert.Single(await desk.Orders.ListAsync(active: true));
        Assert.Equal((inside, true), (order.AssetId, order.NeedsIsolation));
        Assert.Contains("Z12/Z13", order.Isolation);
    }

    [Fact]
    public async Task Faults_count_only_when_the_equipment_is_to_blame_and_only_once()
    {
        var desk = await OpenAsync(Start());
        var id = (await desk.Assets.AddAsync(new() { Code = "K1", Element = "Z12-Z13", InstalledOn = desk.Today.AddYears(-2) })).Id;
        var now = desk.Today.ToDateTime(default);
        OutageRow Outage(OutageCause cause, DateTime at) => new() { Key = Guid.NewGuid(), Scope = desk.Engine.Scope, Section = "Z12-Z13", Device = "TSZ/Z11", Cause = cause, StartedAt = at, EndedAt = at.AddHours(1) };
        OutageRow mine;
        await using (var db = await desk.Database.CreateDbContextAsync())
        {
            db.Outages.AddRange(mine = Outage(OutageCause.Equipment, now.AddDays(-20)), Outage(OutageCause.ThirdParty, now.AddDays(-30)), Outage(OutageCause.Weather, now.AddDays(-40)),
                Outage(OutageCause.Equipment, now.AddYears(-3))); // before this cable was laid
            await db.SaveChangesAsync();
        }
        Assert.Equal(AssetCondition.Fair, (await desk.FindAsync(id)).Assessment.Condition);
        var order = (await desk.Orders.CreateAsync(new() { Kind = OrderKind.Repair, Title = "Spojnica", AssetId = id, OutageId = mine.Id })).Id;
        await FinishAsync(desk, order, null);
        Assert.Equal(AssetCondition.Fair, (await desk.FindAsync(id)).Assessment.Condition); // the same failure
        Assert.True((await desk.Assets.RecordAsync(id, new() { Date = desk.Today, Kind = AssetRecordKind.Repair, Text = "Oštećen plašt" })).Ok);
        Assert.Equal(AssetCondition.Poor, (await desk.FindAsync(id)).Assessment.Condition);
        Assert.Equal(4, (await desk.Reports.FaultsAsync(desk.Engine.Scope, "Z12-Z13")).Count);
    }

    [Fact]
    public async Task Exported_list_can_be_corrected_and_imported_again()
    {
        var desk = await OpenAsync(Start());
        await desk.Assets.AddMissingAsync();
        var cable = await desk.OfAsync("Z12-Z13", AssetKind.Cable);
        Assert.True((await desk.Assets.RecordAsync(cable.Id, new() { Date = desk.Today, Kind = AssetRecordKind.Inspection, Rating = 4, Text = "Uredno" })).Ok);
        Task<byte[]> Export() => desk.BookAsync().ContinueWith(b => AssetReports.Export(b.Result, "Mreža", "Simulacija"));
        async Task<IReadOnlyList<AssetLine>> Read(byte[] file, Action<IXLWorksheet>? change = null)
        {
            using var book = new XLWorkbook(new MemoryStream(file));
            change?.Invoke(book.Worksheet("Oprema"));
            using var copy = new MemoryStream();
            book.SaveAs(copy);
            copy.Position = 0;
            var (lines, messages) = ExcelAssets.Import(copy);
            Assert.Empty(messages);
            return await Task.FromResult(lines!);
        }

        var file = await Export();
        var count = (await desk.BookAsync()).Assets.Count;
        var same = await desk.Assets.PreviewAsync(await Read(file));
        Assert.Equal((0, 0, count, 0), (same.New, same.Changed, same.Same, same.Problems.Count));

        int Column(IXLWorksheet s, string name) => s.Row(1).CellsUsed().First(c => c.GetString() == name).Address.ColumnNumber;
        var lines = await Read(file, s =>
        {
            var row = s.Column(1).CellsUsed().First(c => c.GetString() == cable.Code).Address.RowNumber;
            s.Cell(row, Column(s, "Proizvođač")).Value = "Fabrika kablova";
            s.Cell(row, Column(s, "Tip")).Value = Blank.Value; // an empty cell erases nothing
            s.Cell(row, Column(s, "U pogonu od")).Value = "1.4.2010.";
            s.Cell(row, Column(s, "Datum pregleda")).Value = desk.Today.AddDays(-1).ToDateTime(default);
            s.Cell(row, Column(s, "Ocena (1-5)")).Value = 2;
            var last = s.LastRowUsed()!.RowNumber() + 1;
            s.Cell(last, 1).Value = "TR-1";
            s.Cell(last, Column(s, "Vrsta")).Value = "distributivni transformator";
            s.Cell(last, Column(s, "Element")).Value = "z12";
            s.Cell(last, Column(s, "Naznačena vrednost")).Value = 630;
        });
        var preview = await desk.Assets.PreviewAsync(lines);
        Assert.Equal((1, 1, count - 1, 0), (preview.New, preview.Changed, preview.Same, preview.Problems.Count));
        Assert.Equal(count, (await desk.BookAsync()).Assets.Count); // a preview changes nothing
        Assert.True((await desk.Assets.ImportAsync(lines, "oprema.xlsx")).Ok);

        var view = await desk.FindAsync(cable.Id);
        Assert.Equal(("Fabrika kablova", cable.Type, new DateOnly(2010, 4, 1)), (view.Asset.Manufacturer, view.Asset.Type, view.Asset.InstalledOn));
        Assert.Equal(4, view.Rated!.Rating); // the newer one still counts
        Assert.Contains(await desk.Reports.RecordsAsync(cable.Id), r => r.Rating == 2);
        Assert.Equal(("Z12", 630), ((await desk.OfAsync("Z12", AssetKind.DistributionTransformer)).Element, (await desk.OfAsync("Z12", AssetKind.DistributionTransformer)).RatedValue));
        Assert.Equal(count + 1, (await desk.Assets.PreviewAsync(lines)).Same); // importing twice adds nothing
    }

    [Fact]
    public async Task Import_reports_every_mistake_and_changes_nothing()
    {
        var desk = await OpenAsync(Start());
        await desk.Assets.AddAsync(new() { Code = "R1", Kind = AssetKind.LoadBreakSwitch, Element = "Z12/Z13" });
        static AssetLine Line(int row, string code, AssetKind? kind = null, string? element = null, int? rating = null, DateOnly? on = null) =>
            new(row, code, kind, null, null, element, null, null, null, null, null, null, null, null, null, null, on, rating);
        AssetLine[] lines =
        [
            Line(2, "A"), Line(3, "B", AssetKind.Cable, "nema"), Line(4, "C", AssetKind.Cable, "Z12-Z13", rating: 3), Line(5, "D", AssetKind.Cable, "Z12-Z13", 9, desk.Today),
            Line(6, "E", AssetKind.LoadBreakSwitch, "Z12/Z13"), Line(7, "F", AssetKind.Cable, "Z12-Z13"),
        ];
        var preview = await desk.Assets.PreviewAsync(lines);
        Assert.Equal(["Oprema, red 2", "Oprema, red 3", "Oprema, red 4", "Oprema, red 5", "Z12/Z13"], preview.Problems.Select(p => p.Place));
        Assert.False((await desk.Assets.ImportAsync(lines, "x")).Ok);
        Assert.Single((await desk.BookAsync()).Assets);

        using var book = new XLWorkbook();
        var sheet = book.AddWorksheet("Oprema");
        string[][] rows = [["Inventarski broj", "Vrsta", "U pogonu od", "Godina proizvodnje"], ["A", "Bojler", "juče", "2000,5"], ["a", "Kabl", "", ""], ["", "Kabl", "", ""]];
        for (var r = 0; r < rows.Length; r++) for (var c = 0; c < rows[r].Length; c++) sheet.Cell(r + 1, c + 1).Value = rows[r][c];
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        stream.Position = 0;
        var (read, messages) = ExcelAssets.Import(stream);
        Assert.Null(read);
        Assert.Equal(5, messages.Count);
    }

    [Fact]
    public async Task Roles_and_old_forms_are_checked()
    {
        var desk = await OpenAsync(Start());
        var id = (await desk.Assets.AddAsync(new() { Code = "K1", Element = "Z12-Z13" })).Id;
        var input = AssetInput.From((await desk.FindAsync(id)).Asset);
        Assert.True((await desk.Assets.EditAsync(id, 1, input with { Type = "novi" })).Ok);
        Assert.False((await desk.Assets.EditAsync(id, 1, input with { Type = "stari" })).Ok);

        var dispatcher = await OpenAsync(desk.App, "pera", Roles.Dispatcher);
        Assert.True((await dispatcher.Assets.RecordAsync(id, new() { Date = desk.Today, Text = "Uredno" })).Ok);
        Assert.False((await dispatcher.Assets.RecordAsync(id, new() { Date = desk.Today.AddDays(1), Text = "Sutra" })).Ok);
        Assert.False((await dispatcher.Assets.SavePlanAsync(new() { Title = "x", Months = 1, FirstDue = desk.Today })).Ok);
        Assert.False((await dispatcher.Assets.SaveLifeAsync(AssetKind.Cable, 50)).Ok);
        Assert.False((await dispatcher.Assets.ImportAsync([], "x")).Ok);

        var viewer = await OpenAsync(desk.App, "gost", Roles.Viewer);
        Assert.False((await viewer.Assets.AddAsync(new() { Code = "K2", Element = "Z12-Z13" })).Ok);
        Assert.False((await viewer.Assets.EditAsync(id, 2, input)).Ok);
        Assert.False((await viewer.Assets.RemoveAsync(id)).Ok);
        Assert.False((await viewer.Assets.AddMissingAsync()).Ok);
        Assert.False((await viewer.Assets.RecordAsync(id, new() { Date = desk.Today, Text = "x" })).Ok);
        Assert.Equal("novi", (await viewer.FindAsync(id)).Asset.Type);
    }

    [Fact]
    public async Task Life_entered_by_the_utility_replaces_the_starting_value()
    {
        var desk = await OpenAsync(Start());
        var id = (await desk.Assets.AddAsync(new() { Code = "K1", Element = "Z12-Z13", InstalledOn = desk.Today.AddYears(-35) })).Id;
        Assert.Equal(AssetCondition.Fair, (await desk.FindAsync(id)).Assessment.Condition);
        Assert.True((await desk.Assets.SaveLifeAsync(AssetKind.Cable, 30)).Ok);
        Assert.Equal(AssetCondition.Poor, (await desk.FindAsync(id)).Assessment.Condition);
        Assert.False((await desk.Assets.SaveLifeAsync(AssetKind.Cable, 0)).Ok);
        Assert.True((await desk.Assets.SaveLifeAsync(AssetKind.Cable, null)).Ok);
        Assert.Equal(40, (await desk.Reports.LivesAsync())[AssetKind.Cable]);
    }

    [Fact]
    public async Task Equipment_follows_a_network_with_a_new_name()
    {
        var app = Start();
        var desk = await OpenAsync(app);
        var id = (await desk.Assets.AddAsync(new() { Code = "K1", Element = "Z12-Z13" })).Id;
        var model = SampleGrid.Create();
        var renamed = new GridModel
        {
            Name = "Nova", NominalKv = model.NominalKv, Diagram = model.Diagram, Branches = model.Branches, Switches = model.Switches, Substations = model.Substations, Feeders = model.Feeders,
            Buses = [.. model.Buses.Select(b => b.Index == 5 ? b with { PeakKw = b.PeakKw + 10 } : b)],
        };
        // Somebody has already used a network of this name, with the same inventory number.
        await using (var db = await desk.Database.CreateDbContextAsync())
        {
            db.Assets.Add(new() { Scope = "sim:Nova", Code = "K1", Element = "Z12-Z13" });
            await db.SaveChangesAsync();
        }
        var networks = NetworkVersionTests.Networks(app, await WebTests.SignInAsync(app, "admin", Roles.Administrator));
        Assert.True((await NetworkVersionTests.TakeIntoUseAsync(app, networks, renamed, "nova.xlsx")).Ok);
        Assert.False((await desk.Assets.RemoveAsync(id)).Ok); // a page of the old network

        var next = await OpenAsync(app, "pera");
        Assert.Equal("sim:Nova", next.Engine.Scope);
        var book = await next.BookAsync();
        Assert.Equal(id, Assert.Single(book.Assets, v => v.Asset.Status == AssetStatus.InService).Asset.Id);
        Assert.Equal("K1", (await next.FindAsync(id)).Asset.Code);
        Assert.Equal(2, book.Assets.Count);
    }
}

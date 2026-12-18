using System.Net;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>From a work order to an approved outage, the switching itself and back.</summary>
public sealed class PlannedOutageTests : AppTest
{
    /// <param name="Ana">Writes orders.</param>
    /// <param name="Pera">Approves them.</param>
    private sealed record Scene(WebApplicationFactory<Program> App, GridEngine Engine, WorkOrders Ana, WorkOrders Pera)
    {
        public DateTime Now => Engine.Snapshot.Time;
        public T Get<T>() where T : notnull => App.Services.GetRequiredService<T>();
    }

    private async Task<Scene> OpenAsync()
    {
        var app = Start();
        async Task<WorkOrders> As(string user) => Orders(app, await WebTests.SignInAsync(app, user, Roles.Dispatcher));
        return new(app, app.Services.GetRequiredService<GridHost>().Current, await As("ana"), await As("pera"));
    }

    private static WorkOrders Orders(WebApplicationFactory<Program> app, AccessGuard guard)
    {
        var host = app.Services.GetRequiredService<GridHost>();
        return new(guard, host, host.Current, app.Services.GetRequiredService<WorkFeed>(), app.Services.GetRequiredService<IDbContextFactory<DmsDb>>());
    }

    private static async Task<int> OrderAsync(Scene s, string element, TimeSpan ahead, double hours = 4)
    {
        var from = s.Now + ahead;
        var created = await s.Ana.CreateAsync(new() { Kind = OrderKind.Maintenance, Title = $"Remont {element}", Element = element, NeedsIsolation = true, PlannedFrom = from, PlannedTo = from.AddHours(hours) });
        Assert.True(created.Ok, created.Message);
        return created.Id;
    }

    private static async Task<int> VersionAsync(Scene s, int id) => (await s.Ana.FindAsync(id))!.Version;

    private static async Task<WorkPlanRow> PlanAsync(Scene s, int id) => (await s.Ana.PlannedOfAsync(id))!.Plan!;

    private static void Good(CommandResult result) => Assert.True(result.Ok, result.Message);

    private static void Bad(CommandResult result, string because)
    {
        Assert.False(result.Ok, result.Message);
        Assert.Contains(because, result.Message);
    }

    private static async Task SubmitAsync(Scene s, int id)
    {
        Good(await s.Ana.CalculateAsync(id));
        Good(await s.Ana.SubmitPlanAsync(id, await VersionAsync(s, id)));
    }

    private static async Task ApproveAsync(Scene s, int id)
    {
        await SubmitAsync(s, id);
        Good(await s.Pera.ApprovePlanAsync(id, await VersionAsync(s, id)));
        Assert.Equal(WorkPlanStatus.Approved, (await PlanAsync(s, id)).Status);
    }

    [Fact]
    public async Task The_announcement_names_the_streets_of_the_stations_and_the_key_customers()
    {
        var s = await OpenAsync();
        var id = await OrderAsync(s, "Z13", TimeSpan.FromDays(3));
        Assert.Null(await s.Ana.NoticeAsync(id));
        Good(await s.Ana.CalculateAsync(id));

        var bare = (await s.Ana.NoticeAsync(id))!;
        Assert.False(bare.Final);
        Assert.Equal(["Z13"], bare.Program.Dark.Select(d => d.Id));
        Assert.Contains("Z14", bare.Program.Brief.Select(b => b.Id));
        Assert.Equal(bare.Program.Dark.Concat(bare.Program.Brief).Select(d => d.Id), bare.Unknown.Select(u => u.Id));
        Assert.Contains("Područje trafostanice", bare.Text()[1]);

        // The areas come from Excel, and a station that is not in the network is left out.
        var file = ExcelStationAreas.Export(
            [new(2, "z13", "Ovča", "Lipa 1-25, Javorova"), new(3, "Z99", "Nigde")],
            [new(2, "Z13", "Dom zdravlja Ovča", KeyCustomerKind.Health, "011 123 456"), new(3, "Z14", "Škola", KeyCustomerKind.School)]);
        var (areas, customers, problems) = ExcelStationAreas.Import(new MemoryStream(file));
        Assert.Empty(problems);
        var host = s.Get<GridHost>();
        var desk = new IntegrationDesk(await WebTests.SignInAsync(s.App, "admin", Roles.Administrator), host, s.Get<WorkFeed>(), s.Get<IDbContextFactory<DmsDb>>(), TimeProvider.System);
        var imported = await desk.ImportAreasAsync(areas!, customers!, "podrucja.xlsx");
        Assert.True(imported.Ok, imported.Message);
        Assert.Contains("Z99", imported.Message);
        Assert.Equal((1, 2), await desk.AreaCountsAsync());
        Assert.Contains("Kontakt", ExcelStationAreas.Import(new MemoryStream((await desk.AreasFileAsync())!)).Messages.Select(m => m.Text).DefaultIfEmpty("Kontakt"));

        await ApproveAsync(s, id);
        var notice = (await s.Ana.NoticeAsync(id))!;
        Assert.True(notice.Final);
        Assert.DoesNotContain("Z13", notice.Unknown.Select(u => u.Id));
        var text = string.Join("\n", notice.Text());
        Assert.Contains("Ovča: Lipa 1-25, Javorova.", text);
        Assert.Contains($"od {notice.Program.From:HH:mm} do {notice.Program.To:HH:mm}", text);
        Assert.Equal([("Dom zdravlja Ovča", false), ("Škola", true)], notice.Customers.Select(c => (c.Customer.Name, c.Brief)));
        Assert.Contains("Kratki prekidi napajanja", text);

        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(s.App, "gost", Roles.Viewer, password: password);
        var client = s.App.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "gost", password)).StatusCode);
        var page = WebUtility.HtmlDecode(await client.GetStringAsync($"/radovi/{id}/najava"));
        Assert.Contains("Ovča: Lipa 1-25, Javorova.", page);
        Assert.Contains("href=\"tel:011123456\"", page);
        var word = await client.GetAsync($"/radovi/{id}/najava.docx");
        Assert.Equal(HttpStatusCode.OK, word.StatusCode);
        using (var doc = WordprocessingDocument.Open(new MemoryStream(await word.Content.ReadAsByteArrayAsync()), false))
            Assert.Contains("Dom zdravlja Ovča", doc.MainDocumentPart!.Document.Body!.InnerText);
        Assert.Contains($"/radovi/{id}/najava", await client.GetStringAsync($"/radovi/{id}"));
    }

    [Fact]
    public async Task Somebody_else_approves_and_the_order_stays_as_it_was_approved()
    {
        var s = await OpenAsync();
        var id = await OrderAsync(s, "Z13", TimeSpan.FromDays(3));
        Bad(await s.Ana.SubmitPlanAsync(id, await VersionAsync(s, id)), "Nema pripremljenog");
        Good(await s.Ana.CalculateAsync(id));
        Assert.Equal(["Z13"], (await PlanAsync(s, id)).Program!.Dark.Select(d => d.Id));

        // Another time in the order means another program.
        var order = (await s.Ana.FindAsync(id))!;
        OrderInput Input(DateTime from) => new() { Kind = order.Kind, Title = order.Title, Element = order.Element, NeedsIsolation = true, PlannedFrom = from, PlannedTo = from.AddHours(2) };
        Good(await s.Ana.EditAsync(id, order.Version, Input(order.PlannedFrom!.Value.AddHours(5))));
        Assert.True((await s.Ana.PlannedOfAsync(id))!.IsStale);
        Bad(await s.Ana.SubmitPlanAsync(id, await VersionAsync(s, id)), "Ponovo izračunaj");
        await SubmitAsync(s, id);
        Assert.Equal(1, await s.Ana.CountSubmittedAsync());

        Bad(await s.Ana.ApprovePlanAsync(id, await VersionAsync(s, id)), "neko drugi");
        Bad(await s.Pera.ApprovePlanAsync(id, await VersionAsync(s, id) - 1), "izmenjen");
        Bad(await s.Ana.EditAsync(id, await VersionAsync(s, id), Input(order.PlannedFrom.Value)), "čeka odobrenje");
        Bad(await s.Pera.ReturnPlanAsync(id, " "), "Upiši");
        Good(await s.Pera.ReturnPlanAsync(id, "Izaberi noć"));
        var returned = await PlanAsync(s, id);
        Assert.Equal(WorkPlanStatus.Draft, returned.Status);
        Assert.Contains("Izaberi noć", returned.Comment);

        await ApproveAsync(s, id);
        Bad(await s.Ana.MoveAsync(id, s.Now.AddDays(5)), "odobreno");
        Bad(await s.Ana.CalculateAsync(id), "odobreno");
        Good(await s.Ana.NoticePlanAsync(id));
        Good(await s.Ana.WithdrawPlanAsync(id, "Nema materijala"));
        Assert.Null((await PlanAsync(s, id)).NoticeAt);
        Good(await s.Ana.MoveAsync(id, s.Now.Date.AddDays(5).AddHours(9)));
        Assert.Equal(s.Now.Date.AddDays(5).AddHours(9), (await PlanAsync(s, id)).Program!.From);
        Good(await s.Ana.CancelAsync(id, "Odustajemo"));
        Assert.Equal(WorkPlanStatus.Cancelled, (await PlanAsync(s, id)).Status);
    }

    [Fact]
    public async Task A_work_approved_in_the_meantime_is_taken_into_account()
    {
        var s = await OpenAsync();
        // At a set hour: in the evening peak the two works would be fed from different reserves.
        var ahead = s.Now.Date.AddDays(3).AddHours(10) - s.Now;
        var (first, second) = (await OrderAsync(s, "Z13", ahead), await OrderAsync(s, "Z23", ahead));
        await SubmitAsync(s, first);
        await SubmitAsync(s, second);
        Assert.Equal(second, Assert.Single(await s.Pera.CollidingAsync((await s.Pera.PlannedOfAsync(first))!)).Order.Id);
        Good(await s.Pera.ApprovePlanAsync(first, await VersionAsync(s, first)));
        // Both counted on the same reserve.
        var answer = await s.Pera.ApprovePlanAsync(second, await VersionAsync(s, second));
        Assert.Contains("Nije odobreno", answer.Message);
        var plan = await PlanAsync(s, second);
        Assert.Equal(WorkPlanStatus.Draft, plan.Status);
        Assert.Empty(plan.Program!.Steps.Select(x => x.Switch).Intersect((await PlanAsync(s, first)).Program!.Steps.Select(x => x.Switch)));
        await ApproveAsync(s, second);

        var times = await s.Ana.TimesAsync(second, DateOnly.FromDateTime(s.Now.AddDays(10)));
        Assert.Equal(18, times.Count);
        Assert.All(times, t => Assert.NotNull(t.Program));
    }

    [Fact]
    public async Task The_outage_is_carried_out_recorded_as_planned_and_undone()
    {
        var s = await OpenAsync();
        var id = await OrderAsync(s, "Z13", TimeSpan.FromMinutes(30));
        Bad(await s.Ana.PreparePlanAsync(id, ""), "nije odobreno");
        await SubmitAsync(s, id);
        Bad(await s.Ana.SecureAsync(id), "još nije odobreno");
        Good(await s.Pera.ApprovePlanAsync(id, await VersionAsync(s, id)));

        Bad(await s.Ana.PreparePlanAsync(id, ""), "Nije upisano"); // and it is too early as well
        Good(await s.Ana.NoticePlanAsync(id));
        Bad(await s.Ana.PreparePlanAsync(id, ""), "najavljen za");
        s.Engine.Advance(TimeSpan.FromMinutes(20));
        Good(await s.Ana.PreparePlanAsync(id, ""));
        Assert.Equal(WorkPlanStatus.Active, (await PlanAsync(s, id)).Status);
        var proposal = s.Engine.Snapshot.Plans.Single(p => p.IsActive);
        Good(s.Engine.ApprovePlan(proposal.Id, "ana"));
        Bad(await s.Ana.CancelAsync(id, "x"), "izvršava");
        s.Engine.Advance(TimeSpan.FromMinutes(30));
        Assert.Null(s.Ana.Obstacle((await s.Ana.FindAsync(id))!));
        Bad(await s.Ana.WithdrawPlanAsync(id, "x"), "zabrane");

        Good(await s.Ana.SaveCrewAsync(0, "Ekipa 1", "", "", true));
        Good(await s.Ana.AssignAsync(id, (await s.Ana.CrewsAsync())[0].Id));
        Good(await s.Ana.StartAsync(id));
        var until = (await s.Ana.FindAsync(id))!.PlannedTo!.Value.AddHours(1);
        Bad(await s.Ana.ExtendPlanAsync(id, until.AddHours(-2), false), "posle sadašnjeg");
        Good(await s.Ana.ExtendPlanAsync(id, until, false));
        Assert.Equal(until, (await s.Ana.FindAsync(id))!.PlannedTo);
        foreach (var step in (await s.Ana.FindAsync(id))!.Steps) Good(await s.Ana.SetStepAsync(id, step.Id, true));
        Good(await s.Ana.FinishAsync(id, "Zamenjeno", 8));
        Good(await s.Ana.ReleaseAsync(id));
        var plan = await PlanAsync(s, id);
        Assert.Equal(WorkPlanStatus.Completed, plan.Status);
        Assert.NotEmpty(s.Ana.LeftOut(plan));
        // The way back is calculated in the background.
        for (var i = 0; i < 100 && !s.Engine.Snapshot.Plans.Any(p => p.IsActive); i++) await Task.Delay(100);
        Good(s.Engine.ApprovePlan(s.Engine.Snapshot.Plans.Single(p => p.IsActive).Id, "ana"));
        s.Engine.Advance(TimeSpan.FromMinutes(40));
        Assert.Empty(s.Ana.LeftOut(plan));
        Assert.Equal(0, s.Engine.Snapshot.CustomersOut);

        // Saving runs in the background. Every interruption belongs to the work, also the short ones on other feeders.
        await using var db = OpenDatabase();
        List<OutageRow> rows = [];
        for (var i = 0; i < 100; i++)
        {
            rows = await db.Outages.AsNoTracking().Include(o => o.Stations).ToListAsync();
            if (rows.SelectMany(r => r.Stations).Select(x => x.Station).Distinct().Count() >= 5 && rows.All(r => r.EndedAt is not null)) break;
            await Task.Delay(100);
        }
        Assert.Contains(rows, r => r.Stations.Any(x => x.Station == "Z13"));
        Assert.Contains(rows, r => r.Stations.Any(x => x.Station == "Z16"));
        Assert.All(rows, r => Assert.Equal((OutageCause.Planned, (int?)id), (r.Cause, r.PlannedOrderId)));
    }

    [Fact]
    public async Task More_customers_without_supply_than_announced_need_a_reason()
    {
        var s = await OpenAsync();
        var id = await OrderAsync(s, "Z13", TimeSpan.FromMinutes(10));
        await ApproveAsync(s, id);
        Good(await s.Ana.NoticePlanAsync(id));
        // The reserve of one side has been taken away since the approval.
        foreach (var sw in s.Engine.Model.Switches.Where(x => x.IsOperable && !x.NormallyClosed && (x.Id.Contains("Z17") || x.Id.Contains("I17"))))
            Good(s.Engine.SetTag(sw.Index, "Kvar pogona", "pera"));
        var refused = await s.Ana.PreparePlanAsync(id, "");
        Bad(refused, "nije najavljeno");
        Assert.Contains("Z16", refused.Message);
        Assert.DoesNotContain(s.Engine.Snapshot.Plans, p => p.IsActive);
        Good(await s.Ana.PreparePlanAsync(id, "Hitna zamena, potrošači pozvani telefonom"));
        Assert.Contains((await s.Ana.FindAsync(id))!.Log, l => l.Text.Contains("Razlog: Hitna zamena"));
        // Not approved in the end, so nothing has been switched and it can be withdrawn.
        Good(s.Engine.DismissPlan(s.Engine.Snapshot.Plans.Single(p => p.IsActive).Id, "ana"));
        Good(await s.Ana.WithdrawPlanAsync(id, "Čeka se popravka pogona"));
    }

    [Fact]
    public async Task The_next_shift_learns_about_the_works()
    {
        var s = await OpenAsync();
        var id = await OrderAsync(s, "Z13", TimeSpan.FromHours(3));
        await ApproveAsync(s, id);
        var section = HandoverSection.Describe(s.Engine.Model, s.Engine.Snapshot, [], [(await s.Ana.PlannedOfAsync(id))!]).Single(x => x.Title.StartsWith("Planirani"));
        Assert.Contains("potrošači nisu obavešteni", Assert.Single(section.Lines));
    }

    [Fact]
    public async Task Only_an_administrator_sets_the_notice_period()
    {
        var s = await OpenAsync();
        Assert.Equal(WorkOrders.DefaultNoticeHours, await s.Ana.NoticeHoursAsync());
        Assert.False((await s.Ana.SetNoticeHoursAsync(24)).Ok);
        var admin = Orders(s.App, await WebTests.SignInAsync(s.App, "sef", Roles.Administrator));
        Assert.False((await admin.SetNoticeHoursAsync(-1)).Ok);
        Good(await admin.SetNoticeHoursAsync(72));
        Assert.Equal(72, await s.Ana.NoticeHoursAsync());
    }
}

using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>The checklist of an inspection on the crew's phone, through real requests.</summary>
public sealed class FieldInspectionTests : AppTest
{
    private static string Token(string page) => Regex.Match(page, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;

    private static async Task<(bool Ok, string Text)> DoAsync(HttpClient phone, int order, string action, params (string Name, string Value)[] fields)
    {
        var page = await phone.GetStringAsync($"/teren/nalozi/{order}");
        var form = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Token(page), ["radnja"] = action, ["verzija"] = Regex.Match(page, "name=\"verzija\" value=\"([0-9]+)\"").Groups[1].Value,
        };
        foreach (var (name, value) in fields) form[name] = value;
        var response = await phone.PostAsync($"/teren/nalozi/{order}/radnja", new FormUrlEncodedContent(form));
        var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        return (response.IsSuccessStatusCode, answer.GetProperty("poruka").GetString()!);
    }

    [Fact]
    public async Task The_crew_answers_the_checklist_on_the_phone_and_a_defect_becomes_a_repair_order()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var database = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        var dispatcher = new WorkOrders(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), host, host.Current, app.Services.GetRequiredService<WorkFeed>(), database);
        Assert.True((await dispatcher.SaveCrewAsync(0, "Ekipa 1", "", "", true)).Ok);
        var crew = (await dispatcher.CrewsAsync()).Single().Id;
        var created = await dispatcher.CreateAsync(new() { Kind = OrderKind.Inspection, Title = "Pregled Z14", Element = "Z14" });
        Assert.True(created.Ok, created.Message);
        Assert.True((await dispatcher.AssignAsync(created.Id, crew)).Ok);
        var id = created.Id;

        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "pera", Roles.Crew, password: password);
        await using (var db = await database.CreateDbContextAsync())
            await db.Users.Where(u => u.UserName == "pera").ExecuteUpdateAsync(u => u.SetProperty(x => x.CrewId, crew));
        var phone = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(phone, "pera", password)).StatusCode);

        // Before the work begins there is nothing to tick.
        Assert.DoesNotContain("Lista pregleda", WebUtility.HtmlDecode(await phone.GetStringAsync($"/teren/nalozi/{id}")));
        Assert.True((await DoAsync(phone, id, "krenuli")).Ok);
        var begun = await DoAsync(phone, id, "pocinjemo");
        Assert.True(begun.Ok, begun.Text);

        var page = WebUtility.HtmlDecode(await phone.GetStringAsync($"/teren/nalozi/{id}"));
        var items = WorkOrders.Checklist(host.Current.Model, "Z14", null);
        Assert.Contains($"Lista pregleda (0 od {items.Count})", page);
        Assert.Contains(items[0], page);
        Assert.Contains("name=\"broj\" value=\"0\"", page);

        var refused = await DoAsync(phone, id, "pregled", ("stavka", "0"), ("broj", "0"), ("tekst", ""));
        Assert.False(refused.Ok);
        for (var i = 0; i < items.Count; i++)
        {
            var answer = await DoAsync(phone, id, "pregled", ("stavka", i.ToString()), ("broj", i == 0 ? "0" : "1"), ("tekst", i == 0 ? "napukao izolator" : ""));
            Assert.True(answer.Ok, answer.Text);
        }
        page = WebUtility.HtmlDecode(await phone.GetStringAsync($"/teren/nalozi/{id}"));
        Assert.Contains($"Lista pregleda ({items.Count} od {items.Count})", page);
        Assert.Contains("nedostatak: napukao izolator", page);

        var finished = await DoAsync(phone, id, "zavrsi", ("tekst", "Pregledano"), ("broj", "2"));
        Assert.True(finished.Ok, finished.Text);
        Assert.Contains("otvoren nalog za otklanjanje", finished.Text);
        await using (var db = await database.CreateDbContextAsync())
            Assert.Contains("napukao izolator", (await db.Orders.SingleAsync(o => o.Kind == OrderKind.Repair && o.Element == "Z14")).Description);
    }
}

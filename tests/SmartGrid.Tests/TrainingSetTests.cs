using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core.Learning;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Examples are gathered from the usual work and from marks, and nothing learns until the installation allows it.</summary>
public class TrainingSetTests : AppTest
{
    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();

    private static async Task<ModelDesk> DeskAsync(WebApplicationFactory<Program> app, string name, string role) =>
        ActivatorUtilities.CreateInstance<ModelDesk>(app.Services.CreateScope().ServiceProvider, await WebTests.SignInAsync(app, name, role), Get<GridHost>(app).Current);

    private static ModelAnswerRow Answer(string scope, string task, string subject, string input, string answer, ModelVerdict verdict, string correction = "", double sure = 0.5, float[]? seen = null, int daysAgo = 0) => new()
    {
        Scope = scope, Model = task switch { "wave" => WaveModel.Name, "meter" => MeterModel.Name, _ => LanguageTasks.Name }, Task = task, Subject = subject, Input = input, Answer = answer, Correction = correction,
        Verdict = verdict, Confidence = sure, At = DateTime.UtcNow.AddDays(-daysAgo), User = "ana", DecidedBy = verdict == ModelVerdict.None ? "" : "ana", Features = seen is null ? null : ModelBook.Pack(seen),
    };

    [Fact]
    public async Task Marks_and_the_usual_work_make_one_set_of_examples()
    {
        var app = Start();
        var scope = Get<GridHost>(app).Current.Scope;
        await using (var db = await Get<IDbContextFactory<DmsDb>>(app).CreateDbContextAsync())
        {
            db.Calls.Add(new() { Scope = scope, ReceivedAt = DateTime.Now, ReceivedBy = "ana", Kind = CallKind.Danger, Note = "visi žica, zovite 011/234-5678 ili pera@example.com" });
            db.Calls.Add(new() { Scope = scope, ReceivedAt = DateTime.Now, ReceivedBy = "ana", Kind = CallKind.NoSupply, Note = "nema struje" });
            // Chosen by the customer and not by a dispatcher.
            db.Calls.Add(new() { Scope = scope, ReceivedAt = DateTime.Now, ReceivedBy = "ana", Kind = CallKind.Other, Note = "Sa javne strane. mrak" });
            var outage = new OutageRow { Key = Guid.NewGuid(), Scope = scope, StartedAt = DateTime.Now, Cause = OutageCause.Vegetation };
            var unknown = new OutageRow { Key = Guid.NewGuid(), Scope = scope, StartedAt = DateTime.Now, Cause = OutageCause.Unknown };
            db.Outages.AddRange(outage, unknown);
            await db.SaveChangesAsync();
            db.Orders.Add(new() { Scope = scope, Kind = OrderKind.Repair, Status = OrderStatus.Done, OutageId = outage.Id, Result = "isečena grana", FinishedAt = DateTime.Now });
            db.Orders.Add(new() { Scope = scope, Kind = OrderKind.Repair, Status = OrderStatus.Done, OutageId = unknown.Id, Result = "uključeno", FinishedAt = DateTime.Now });
            await db.SaveChangesAsync();
            var second = await db.Calls.SingleAsync(c => c.Kind == CallKind.NoSupply);
            // A person has marked what was read from this call, so the call does not count twice.
            db.ModelAnswers.Add(Answer(scope, "call", second.Id.ToString(), second.Note, "{\"kind\":\"other\",\"signs\":[],\"scope\":\"\",\"address\":\"\"}", ModelVerdict.Corrected, "{\"kind\":\"no_supply\",\"signs\":[],\"scope\":\"\",\"address\":\"\"}"));
            db.ModelAnswers.Add(Answer("live", "wave", "7", "zapis", nameof(WaveKind.Arc), ModelVerdict.Confirmed, seen: [0.5f, -1.25f]));
            db.ModelAnswers.Add(Answer(scope, "wave", "8", "zapis", nameof(WaveKind.Inrush), ModelVerdict.None, sure: 0.9));
            db.ModelAnswers.Add(Answer(scope, "wave", "9", "zapis", nameof(WaveKind.Arc), ModelVerdict.None, sure: 0.4));
            await db.SaveChangesAsync();
        }
        var desk = await DeskAsync(app, "admin", Roles.Administrator);
        var sets = (await desk.ExamplesAsync()).ToDictionary(e => e.Task);
        Assert.Equal((1, 1, 1, 2), (sets["call"].Judged, sets["call"].Corrected, sets["call"].Work, sets["call"].Simulated));
        Assert.Equal((0, 1), (sets["note"].Judged, sets["note"].Work));
        Assert.Equal((1, 0, 0, 2), (sets["wave"].Judged, sets["wave"].Corrected, sets["wave"].Simulated, sets["wave"].Waiting));
        Assert.Equal(Enum.GetValues<WaveKind>().Length - 1, sets["wave"].Missing.Count);
        Assert.Equal(0, sets["ask"].Total);

        var lines = (await desk.ExportAsync())!.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Assert.Equal(4, lines.Count);
        var danger = Assert.Single(lines, l => l.GetProperty("by").GetString() == "work" && l.GetProperty("task").GetString() == "call");
        Assert.Equal("visi žica, zovite [tel] ili [e-mail]", danger.GetProperty("text").GetString());
        Assert.Equal("danger", danger.GetProperty("answer").GetProperty("kind").GetString());
        Assert.Equal("vegetation", Assert.Single(lines, l => l.GetProperty("task").GetString() == "note").GetProperty("answer").GetProperty("cause").GetString());
        var wave = Assert.Single(lines, l => l.GetProperty("task").GetString() == "wave");
        Assert.False(wave.GetProperty("simulated").GetBoolean());
        Assert.Equal([0.5, -1.25], wave.GetProperty("seen").EnumerateArray().Select(v => v.GetDouble()));

        // The least sure answer is asked about first, and a marked one is not asked about again.
        Assert.Equal(["9", "8"], (await desk.AnswersAsync(null, waiting: true)).Select(a => a.Subject));
        Assert.Null(await (await DeskAsync(app, "ana", Roles.Dispatcher)).ExportAsync());
        Assert.Empty(await (await DeskAsync(app, "gost", Roles.Viewer)).ExamplesAsync());
    }

    [Fact]
    public async Task A_text_that_says_nothing_is_not_an_example()
    {
        var app = Start();
        await using (var db = await Get<IDbContextFactory<DmsDb>>(app).CreateDbContextAsync())
        {
            void Call(CallKind kind, string note) => db.Calls.Add(new() { Scope = "live", ReceivedAt = DateTime.Now, ReceivedBy = "ana", Kind = kind, Note = note });
            Call(CallKind.NoSupply, "Zvao je ponovo.");
            Call(CallKind.BadVoltage, "zvao je ponovo");
            Call(CallKind.NoSupply, "Mrak u celoj ulici");
            Call(CallKind.NoSupply, "mrak u celoj ulici!");
            await db.SaveChangesAsync();
        }
        var calls = (await (await DeskAsync(app, "admin", Roles.Administrator)).ExamplesAsync()).Single(e => e.Task == "call");
        Assert.Equal((1, 0), (calls.Work, calls.Simulated));
        Assert.Equal(1, Assert.Single(calls.Kinds).Count);
    }

    [Fact]
    public async Task Nothing_learns_until_the_installation_allows_it()
    {
        var app = Start();
        Assert.False(Get<ModelBook>(app).Learning);
        var refused = await (await DeskAsync(app, "admin", Roles.Administrator)).TeachAsync(WaveModel.Name);
        Assert.False(refused.Ok);
        Assert.Contains("isključeno", refused.Message);
    }

    [Fact]
    public async Task Old_texts_go_and_old_examples_stay_without_a_name()
    {
        var app = Start();
        var old = ModelBook.KeptDays + 1;
        const string Reading = "{\"kind\":\"other\",\"signs\":[],\"scope\":\"\",\"address\":\"\"}";
        await using (var db = await Get<IDbContextFactory<DmsDb>>(app).CreateDbContextAsync())
        {
            db.ModelAnswers.AddRange(Answer("live", "call", "1", "stari", Reading, ModelVerdict.None, daysAgo: old), Answer("live", "call", "2", "ocenjen, tel. 064 123 4567", Reading, ModelVerdict.Confirmed, daysAgo: old), Answer("live", "call", "3", "nov", Reading, ModelVerdict.None));
            await db.SaveChangesAsync();
        }
        await Get<ModelReader>(app).CleanAsync();
        await using var after = await Get<IDbContextFactory<DmsDb>>(app).CreateDbContextAsync();
        var rows = await after.ModelAnswers.OrderBy(a => a.Subject).ToListAsync();
        Assert.Equal(["2", "3"], rows.Select(r => r.Subject));
        Assert.Equal(("ocenjen, tel. [tel]", "", ""), (rows[0].Input, rows[0].User, rows[0].DecidedBy));
        Assert.Equal("ana", rows[1].User);
    }

    [Theory]
    [InlineData("kvar 31.12.2026 u 14:30 kod Z12-Z13", "kvar 31.12.2026 u 14:30 kod Z12-Z13")]
    [InlineData("od 2026-12-31 14:30 nema struje", "od 2026-12-31 14:30 nema struje")]
    [InlineData("moj broj je +381 64 123 45 67", "moj broj je [tel]")]
    [InlineData("napon 10,2 kV, struja 250 A", "napon 10,2 kV, struja 250 A")]
    public void Only_telephone_numbers_and_mail_are_hidden(string text, string expected) => Assert.Equal(expected, TrainingSet.Mask(text));
}

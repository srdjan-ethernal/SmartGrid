using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>The models inside the application: what is written down, who may decide, and what happens when the language model is not there.</summary>
public class ModelDeskTests : AppTest
{
    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();

    /// <summary>Stands for the server of the language model.</summary>
    private sealed class Server(Func<string, string?> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls;
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            if (request.Method == HttpMethod.Get) return new(HttpStatusCode.OK);
            Calls++;
            var body = await request.Content!.ReadFromJsonAsync<JsonNode>(cancel);
            if (answer(body!["messages"]![1]!["content"]!.GetValue<string>()) is not { } text) throw new HttpRequestException("gone");
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { choices = new[] { new { message = new { content = text }, logprobs = new { content = new[] { new { logprob = -0.1 }, new { logprob = -0.01 } } } } } }),
            };
        }
    }

    private static LanguageModel Language(WebApplicationFactory<Program> app, Server server, string address = "http://127.0.0.1:5341") => new(server,
        LanguageOptions.Read(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Models:Language:Address"] = address }).Build()), Get<ModelBook>(app), NullLogger<LanguageModel>.Instance);

    private static ModelReader Reader(WebApplicationFactory<Program> app, LanguageModel language) => new(Get<GridHost>(app), Get<IDbContextFactory<DmsDb>>(app), Get<ModelBook>(app), language, Get<WorkFeed>(app));

    private static async Task<ModelDesk> DeskAsync(WebApplicationFactory<Program> app, LanguageModel language, string role = Roles.Administrator) => new(
        await WebTests.SignInAsync(app, role == Roles.Viewer ? "gost" : role == Roles.Dispatcher ? "ana" : "admin", role), Get<GridHost>(app), Get<GridHost>(app).Current, Get<IDbContextFactory<DmsDb>>(app), Get<ModelBook>(app), Get<WorkFeed>(app), Get<LoadForecaster>(app), language, Reader(app, language));

    private static async Task<Assistant> AssistantAsync(WebApplicationFactory<Program> app, LanguageModel language, string role = Roles.Dispatcher)
    {
        var guard = await WebTests.SignInAsync(app, role == Roles.Viewer ? "gost" : "ana", role);
        return Create(app, guard, language);
    }

    private static Assistant Create(WebApplicationFactory<Program> app, AccessGuard guard, LanguageModel language)
    {
        var services = app.Services.CreateScope().ServiceProvider;
        T Desk<T>() => ActivatorUtilities.CreateInstance<T>(services, guard);
        var orders = Desk<WorkOrders>();
        return ActivatorUtilities.CreateInstance<Assistant>(services, guard, language, orders, Desk<RiskDesk>(), Desk<StockDesk>(), ActivatorUtilities.CreateInstance<MeterCheckDesk>(services, guard, orders),
            ActivatorUtilities.CreateInstance<ProposalDesk>(services, guard, orders, Desk<OutageDesk>(), ActivatorUtilities.CreateInstance<AssetDesk>(services, guard, orders), Desk<RiskDesk>(), ActivatorUtilities.CreateInstance<MeterCheckDesk>(services, guard, orders),
                ActivatorUtilities.CreateInstance<PhaseBalanceDesk>(services, guard, orders)), Desk<RecordSearch>());
    }

    [Theory]
    [InlineData("http://127.0.0.1:5341", true)]
    [InlineData("http://10.2.3.4:8080", true)]
    [InlineData("http://192.168.1.5", true)]
    [InlineData("http://[::1]:5341", true)]
    [InlineData("http://ai-server:5341", true)]
    [InlineData("http://ai.distribucija.local", true)]
    [InlineData("https://api.example.com", false)]
    [InlineData("http://8.8.8.8", false)]
    [InlineData("http://172.40.0.1", false)]
    public void Only_addresses_inside_the_utility_are_used(string address, bool inside) => Assert.Equal(inside, LanguageOptions.IsInside(new(address)));

    [Fact]
    public async Task Texts_never_go_to_an_address_outside()
    {
        var app = Start();
        var server = new Server(_ => "{}");
        var read = await Language(app, server, "https://api.example.com").CallAsync("visi žica");
        Assert.True(read.ByRules);
        Assert.True(read.Value.Danger);
        Assert.Equal(0, server.Calls);
    }

    [Fact]
    public async Task Without_the_model_words_decide_and_nobody_waits_for_it_twice()
    {
        var app = Start();
        var server = new Server(_ => null);
        var language = Language(app, server);
        Assert.True((await language.CallAsync("nema struje")).ByRules);
        Assert.True((await language.CallAsync("nema struje")).ByRules);
        Assert.Equal(1, server.Calls);
    }

    [Fact]
    public async Task Calls_are_read_once_judged_and_kept()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        await using (var db = await Get<IDbContextFactory<DmsDb>>(app).CreateDbContextAsync())
        {
            db.Calls.Add(new() { Scope = engine.Scope, ReceivedAt = engine.Snapshot.Time, Kind = CallKind.NoSupply, Station = engine.Model.Buses.First(b => !b.IsSource).Id, Note = "nema struje, a drvo je palo na vod" });
            await db.SaveChangesAsync();
        }
        var server = new Server(_ => "{\"kind\":\"no_supply\",\"signs\":[],\"scope\":\"\",\"address\":\"Ulica 5\"}");
        var language = Language(app, server);
        Assert.Equal(1, await Reader(app, language).ReadAsync());
        Assert.Equal(0, await Reader(app, language).ReadAsync());
        var desk = await DeskAsync(app, language);
        var row = Assert.Single(await desk.AnswersAsync(null));
        var read = ModelBook.Call(row)!;
        // The words saw the tree although the model did not, and the address was never written.
        Assert.True(read.Danger);
        Assert.Equal("", read.Address);
        Assert.InRange(row.Confidence, 0.85, 0.95);
        Assert.Contains(row.Subject, (await desk.ReadingsAsync("call", [int.Parse(row.Subject)])).Keys);
        var guest = await DeskAsync(app, language, Roles.Viewer);
        Assert.Empty(await guest.ReadingsAsync("call", [int.Parse(row.Subject)]));

        Assert.False((await guest.JudgeAsync(row.Id, null)).Ok);
        Assert.True((await desk.JudgeAsync(row.Id, "{\"kind\":\"other\",\"signs\":[]}")).Ok);
        Assert.Equal("other", ModelBook.Call(Assert.Single(await desk.AnswersAsync(null)))!.Kind);
        Assert.Contains("drvo je palo", await desk.ExportAsync());
        Assert.Equal((1, 0), (await desk.CardsAsync())!.Where(c => c.Name == LanguageTasks.Name).Select(c => (c.Judged, c.Right)).Single());
    }

    [Fact]
    public async Task Recordings_are_recognised_and_a_cable_that_gives_way_is_announced()
    {
        var app = Start();
        var language = Language(app, new(_ => null));
        var desk = await DeskAsync(app, language);
        var recordings = new FaultRecordingDesk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), Get<GridHost>(app), Get<GridHost>(app).Current, Get<IDbContextFactory<DmsDb>>(app));
        Assert.True((await recordings.ProbeAsync()).Ok);
        Assert.Equal(7, await Reader(app, language).ReadAsync());
        var rows = (await recordings.ListAsync())!;
        var read = await desk.ReadingsAsync("wave", [.. rows.Select(r => r.Id)]);
        Assert.Equal([WaveKind.SelfClearing, WaveKind.SelfClearing, WaveKind.TreeContact, WaveKind.ShortCircuit, WaveKind.BrokenConductor, WaveKind.Inrush, WaveKind.Lightning],
            rows.OrderBy(r => r.Id).Select(r => ModelBook.Wave(read[r.Id.ToString()])!.Value));
        var warning = Assert.Single(await desk.CableWarningsAsync());
        Assert.Equal((Get<GridHost>(app).Current.Model.Feeders[0].Id, 2), (warning.Feeder, warning.Count));
        // A person says one of them was something else, and the warning goes.
        var one = read[rows.OrderBy(r => r.Id).First().Id.ToString()];
        Assert.True((await desk.JudgeAsync(one.Id, nameof(WaveKind.Lightning))).Ok);
        Assert.Empty(await desk.CableWarningsAsync());
    }

    [Fact]
    public async Task Only_the_administrator_turns_a_model_off_and_a_silent_one_is_not_shown()
    {
        var app = Start();
        var language = Language(app, new(_ => null));
        Assert.False((await (await DeskAsync(app, language, Roles.Dispatcher)).SetStateAsync(WaveModel.Name, ModelState.Off)).Ok);
        var desk = await DeskAsync(app, language);
        Assert.True((await desk.SetStateAsync(WaveModel.Name, ModelState.Shadow)).Ok);
        var book = Get<ModelBook>(app);
        Assert.True(book.Runs(WaveModel.Name));
        Assert.False(book.Shown(WaveModel.Name));
        Assert.Empty(await desk.ReadingsAsync("wave", [1]));
        Assert.True((await desk.SetStateAsync(WaveModel.Name, ModelState.Off)).Ok);
        Assert.False(book.Runs(WaveModel.Name));
    }

    [Fact]
    public async Task A_model_learns_from_corrections_only_when_it_gets_better()
    {
        var app = Start(configure: b => b.UseSetting("Models:Learning", "On"));
        var book = Get<ModelBook>(app);
        Assert.True(book.Learning);
        var desk = await DeskAsync(app, Language(app, new(_ => null)));
        Assert.False((await desk.TeachAsync(WaveModel.Name)).Ok);
        var random = new Random(6);
        await using (var db = await Get<IDbContextFactory<DmsDb>>(app).CreateDbContextAsync())
        {
            for (var i = 0; i < 24; i++)
                db.ModelAnswers.Add(new()
                {
                    Scope = "x", Model = WaveModel.Name, Task = "wave", Subject = i.ToString(), At = DateTime.UtcNow, Answer = nameof(WaveKind.TreeContact), Features = ModelBook.Pack(WaveModel.Input(WaveSimulator.Make(WaveKind.TreeContact, random))!),
                    Verdict = ModelVerdict.Confirmed,
                });
            await db.SaveChangesAsync();
        }
        // It already knows all of these, so there is nothing to gain and the present one stays.
        var same = await desk.TeachAsync(WaveModel.Name);
        Assert.False(same.Ok, same.Message);
        Assert.Equal(NeuralNet.Shipped(WaveModel.Name).Info.Version, book.Net(WaveModel.Name).Info.Version);
    }

    [Theory]
    [InlineData("outages")]
    [InlineData("reliability")]
    [InlineData("worst")]
    [InlineData("calls")]
    [InlineData("orders")]
    [InlineData("crews")]
    [InlineData("alarms")]
    [InlineData("load")]
    [InlineData("forecast")]
    [InlineData("voltage")]
    [InlineData("supply")]
    [InlineData("effect")]
    [InlineData("station")]
    [InlineData("faults")]
    [InlineData("risk")]
    [InlineData("customers")]
    [InlineData("stock")]
    [InlineData("losses")]
    [InlineData("theft")]
    [InlineData("works")]
    [InlineData("first")]
    [InlineData("search")]
    [InlineData("switch")]
    [InlineData("none")]
    public async Task Every_question_gets_an_answer(string command)
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var feeder = engine.Model.Feeders[0].Id;
        var closed = engine.Snapshot.Closed.ToArray();
        var guard = await WebTests.SignInAsync(app, "ana", Roles.Dispatcher);
        foreach (var place in new[] { "", feeder, engine.Model.Buses.First(b => !b.IsSource).Id, "Nigdina" })
        {
            var assistant = Create(app, guard, Language(app, new(_ => $$"""{"do":"{{command}}","place":"{{place}}","when":""}""")));
            var reply = await assistant.AskAsync($"pitanje {place}");
            Assert.NotNull(reply);
            Assert.False(reply.ByRules);
            Assert.NotEqual("", reply.Title);
        }
        // Whatever was asked, nothing was switched.
        Assert.Equal(closed, engine.Snapshot.Closed);
    }

    [Fact]
    public async Task Effect_agrees_with_the_preview_of_the_switch_and_a_misunderstanding_is_corrected()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var feeder = engine.Model.Feeders[0];
        var assistant = await AssistantAsync(app, Language(app, new(_ => $$"""{"do":"load","place":"{{feeder.Id}}","when":""}""")));
        var wrong = (await assistant.AskAsync($"šta ako ispadne {feeder.Id}"))!;
        var right = (await assistant.CorrectAsync(wrong, "effect"))!;
        Assert.Contains(engine.Preview(feeder.HeadSwitch, false).CustomersLost.ToString("N0"), right.Title);
        await using var db = await Get<IDbContextFactory<DmsDb>>(app).CreateDbContextAsync();
        Assert.Equal(ModelVerdict.Corrected, (await db.ModelAnswers.SingleAsync()).Verdict);
    }

    [Fact]
    public async Task Empty_homes_go_down_the_list_of_suspects()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        await using var db = await Get<IDbContextFactory<DmsDb>>(app).CreateDbContextAsync();
        await MeterChecks.ProbeAsync(db, engine);
        var rules = await MeterChecks.ViewAsync(db, engine);
        var model = await MeterChecks.ViewAsync(db, engine, Get<ModelBook>(app));
        Assert.All(rules.Suspects, s => Assert.Null(s.Opinion));
        Assert.Contains(model.Suspects, s => s.Opinion is not null);
        double Place(MeterCheckView v, MeterKind kind) => v.Suspects.Select((s, i) => (s, i)).Where(x => model.Suspects.First(m => m.Number == x.s.Number).Opinion is { } o && ModelBook.Meter(o) == kind).Select(x => x.i / (double)v.Suspects.Count).DefaultIfEmpty(-1).Average();
        if (Place(model, MeterKind.Empty) is >= 0 and var empty) Assert.True(empty >= Place(rules with { Suspects = [.. rules.Suspects.Where(r => model.Suspects.Any(m => m.Number == r.Number))] }, MeterKind.Empty));
    }
}

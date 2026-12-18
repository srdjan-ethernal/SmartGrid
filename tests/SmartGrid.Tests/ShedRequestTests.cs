using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Integrations;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

public class ShedRequestTests : AppTest
{
    [Fact]
    public async Task Ems_request_waits_for_the_dispatcher_then_blocks_take_turns_until_it_is_called_off()
    {
        var app = Start();
        var services = app.Services;
        var (host, database, feed) = (services.GetRequiredService<GridHost>(), services.GetRequiredService<IDbContextFactory<DmsDb>>(), services.GetRequiredService<WorkFeed>());
        var engine = host.Current;
        var integration = new IntegrationDesk(await WebTests.SignInAsync(app, "admin", Roles.Administrator), host, feed, database, TimeProvider.System);
        var key = await integration.AddAsync("EMS", SystemKind.Transmission, SystemKind.Transmission.DefaultStaleMinutes());
        Assert.True(key.Ok, key.Message);
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Add(ExternalApi.KeyHeader, key.Key);
        var now = engine.Snapshot.Time;
        DateTimeOffset At(DateTime t) => new(t, TimeZoneInfo.Local.GetUtcOffset(t));

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{ExternalApi.Prefix}/redukcija", new ZahtevRedukcije("R-0", -1, null, At(now.AddHours(1)), 60))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{ExternalApi.Prefix}/redukcija", new ZahtevRedukcije("R-0", 2, null, At(now.AddHours(30)), 60))).StatusCode);
        var sent = await client.PostAsJsonAsync($"{ExternalApi.Prefix}/redukcija", new ZahtevRedukcije("R-1", 2, null, At(now.AddHours(3)), 60));
        Assert.True(sent.IsSuccessStatusCode, await sent.Content.ReadAsStringAsync());
        Assert.Equal("ceka-potvrdu", (await sent.Content.ReadFromJsonAsync<StanjeRedukcije>())!.Stanje);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{ExternalApi.Prefix}/redukcija", new ZahtevRedukcije("R-1", 2, null, At(now.AddHours(3)), 60))).StatusCode);

        LoadSheddingDesk Desk(AccessGuard guard) => new(guard, host, engine, database, feed);
        var dispatcher = Desk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        var viewer = Desk(await WebTests.SignInAsync(app, "vid", Roles.Viewer));
        var request = Assert.Single(await dispatcher.RequestsAsync());
        Assert.False((await viewer.AcceptAsync(request.Id)).Ok);
        var accepted = await dispatcher.AcceptAsync(request.Id);
        Assert.True(accepted.Ok, accepted.Message);

        await using var db = await database.CreateDbContextAsync();
        ShedRequestRow Row() => db.ShedRequests.AsNoTracking().Single(r => r.Reference == "R-1");
        var row = Row();
        Assert.Equal(ShedStatus.Running, row.Status);
        Assert.Equal(1, row.BlockOff);
        var blocks = row.ReadBlocks();
        Assert.True(blocks.Count >= 2, $"blokova {blocks.Count}");
        bool Off(int block) => blocks[block - 1].Feeders.All(f => !engine.Snapshot.Closed[f.HeadSwitch]);
        bool On(int block) => blocks[block - 1].Feeders.All(f => engine.Snapshot.Closed[f.HeadSwitch]);
        Assert.True(Off(1));
        Assert.True(On(2));
        var state = (await client.GetFromJsonAsync<StanjeRedukcije>($"{ExternalApi.Prefix}/redukcija/R-1"))!;
        Assert.Equal("u-toku", state.Stanje);
        Assert.Equal(1, state.IskljucenBlok);
        Assert.True(state.IskljucenoMw >= 2 * 0.9, $"{state.IskljucenoMw}");

        // The next slot: block 2 goes off before block 1 comes back.
        engine.Advance(TimeSpan.FromMinutes(61));
        Assert.True(await ShedRequests.StepAsync(db, engine, host.Audit));
        Assert.Equal(2, Row().BlockOff);
        Assert.True(Off(2));
        Assert.True(On(1));
        Assert.False(await ShedRequests.StepAsync(db, engine, host.Audit));

        var cancelled = await client.DeleteAsync($"{ExternalApi.Prefix}/redukcija/R-1");
        Assert.True(cancelled.IsSuccessStatusCode, await cancelled.Content.ReadAsStringAsync());
        Assert.Equal("otkazan", (await cancelled.Content.ReadFromJsonAsync<StanjeRedukcije>())!.Stanje);
        Assert.True(On(1));
        Assert.True(On(2));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{ExternalApi.Prefix}/redukcija/nema")).StatusCode);

        // A refusal needs a reason, which the EMS then reads.
        await client.PostAsJsonAsync($"{ExternalApi.Prefix}/redukcija", new ZahtevRedukcije("R-2", 2, null, At(engine.Snapshot.Time.AddHours(1)), 30));
        var second = (await dispatcher.RequestsAsync()).First(r => r.Reference == "R-2");
        Assert.False((await dispatcher.RefuseAsync(second.Id, " ")).Ok);
        Assert.True((await dispatcher.RefuseAsync(second.Id, "mreža je u havariji")).Ok);
        var refused = (await client.GetFromJsonAsync<StanjeRedukcije>($"{ExternalApi.Prefix}/redukcija/R-2"))!;
        Assert.Equal("odbijen", refused.Stanje);
        Assert.Equal("mreža je u havariji", refused.Napomena);
    }

    [Fact]
    public void A_schedule_of_blocks_follows_the_slots()
    {
        var row = new ShedRequestRow { From = new(2026, 12, 18, 18, 0, 0), Until = new(2026, 12, 18, 21, 0, 0), SlotMinutes = 60 };
        Assert.Null(ShedRequests.BlockAt(row, 2, row.From.AddMinutes(-1)));
        Assert.Equal(1, ShedRequests.BlockAt(row, 2, row.From));
        Assert.Equal(2, ShedRequests.BlockAt(row, 2, row.From.AddMinutes(60)));
        Assert.Equal(1, ShedRequests.BlockAt(row, 2, row.From.AddMinutes(150)));
        Assert.Null(ShedRequests.BlockAt(row, 2, row.Until));
    }
}

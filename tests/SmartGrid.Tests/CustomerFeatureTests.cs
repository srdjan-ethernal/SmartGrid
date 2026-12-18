using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Messages to customers, the public page, voltage advice, requests for a connection, inspections, chargers and batteries.</summary>
public sealed class CustomerFeatureTests : AppTest
{
    [Fact]
    public async Task Customers_hear_of_an_outage_and_of_the_return_once_and_the_public_sees_places()
    {
        var app = Start();
        var engine = app.Services.GetRequiredService<GridHost>().Current;
        var now = engine.Snapshot.Time;
        var database = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        var notices = app.Services.GetRequiredService<CustomerNotices>();
        var guard = await WebTests.SignInAsync(app, "ana", Roles.Dispatcher);

        Assert.False((await notices.AddAsync(guard, "Z16", "Marko", MessageChannel.Sms, "telefon")).Ok);
        Assert.False((await notices.AddAsync(guard, "NEMA", "Marko", MessageChannel.Sms, "+381641234567")).Ok);
        Assert.True((await notices.AddAsync(guard, "Z16", "Marko", MessageChannel.Sms, "+381 64 123 4567")).Ok);
        Assert.True((await notices.AddAsync(guard, "z16", "Jelena", MessageChannel.Email, "jelena@primer.rs")).Ok);
        Assert.False((await notices.AddAsync(await WebTests.SignInAsync(app, "gost", Roles.Viewer), "Z16", "", MessageChannel.Sms, "+381641111111")).Ok);

        OutageRow outage;
        await using (var db = await database.CreateDbContextAsync())
        {
            db.StationAreas.Add(new() { Station = "Z16", Place = "Naselje Test", Streets = "Prva, Druga" });
            outage = new OutageRow
            {
                Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Reported, Cause = OutageCause.Weather, StartedAt = now.AddMinutes(-10), Device = "Z16",
                Stations = [new() { Station = "Z16", Name = "TS Z16", Customers = 25, From = now.AddMinutes(-10) }],
            };
            db.Outages.Add(outage);
            // Too short to be told.
            db.Outages.Add(new OutageRow
            {
                Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Reported, Cause = OutageCause.Weather, StartedAt = now.AddMinutes(-1), Device = "Z17",
                Stations = [new() { Station = "Z16", Name = "TS Z16", Customers = 25, From = now.AddMinutes(-1) }],
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(2, await notices.ScanAsync(engine, OperatingMode.Simulation));
        Assert.Equal(0, await notices.ScanAsync(engine, OperatingMode.Simulation));
        await using (var db = await database.CreateDbContextAsync())
        {
            var messages = await db.CustomerMessages.OrderBy(m => m.Id).ToListAsync();
            Assert.All(messages, m => Assert.Equal((MessageKind.Outage, MessageStatus.Held, outage.Id), (m.Kind, m.Status, m.OutageId)));
            Assert.Equal(["+381641234567", "jelena@primer.rs"], messages.Select(m => m.Address));
            Assert.Contains("Naselje Test (Prva, Druga)", messages[0].Text);
        }
        // Nothing leaves the system in a simulation, even with a gateway.
        Assert.Equal(0, await notices.SendAsync());

        var page = WebUtility.HtmlDecode(await app.CreateClient().GetStringAsync("/javno"));
        Assert.Contains("Naselje Test (Prva, Druga)", page);
        Assert.Contains("SIMULACIJA", page);
        Assert.DoesNotContain("TS Z16", page);

        await using (var db = await database.CreateDbContextAsync())
        {
            var row = await db.Outages.Include(o => o.Stations).SingleAsync(o => o.Id == outage.Id);
            row.EndedAt = row.Stations[0].To = now;
            await db.SaveChangesAsync();
        }
        Assert.Equal(2, await notices.ScanAsync(engine, OperatingMode.Simulation));
        await using (var db = await database.CreateDbContextAsync())
            Assert.Equal(2, await db.CustomerMessages.CountAsync(m => m.Kind == MessageKind.Restored && m.Text.Contains("Napajanje je vraćeno")));
        Assert.Equal(0, await notices.ScanAsync(engine, OperatingMode.Simulation));
    }

    [Fact]
    public void A_regulator_set_too_low_is_moved_up_until_every_station_is_within_the_band()
    {
        var model = SampleGrid.Create();
        var topology = Topology.Trace(model, model.NormalState());
        var kw = model.Buses.Select(b => b.PeakKw * 0.8).ToArray();
        var kvar = model.Buses.Select(b => b.PeakKw * 0.8 * Math.Tan(Math.Acos(b.PowerFactor))).ToArray();
        var taps = Enumerable.Repeat(-6, model.Substations.Count).ToArray();

        var study = VoltageStudy.Create(model, topology, new BusLoads(kw, kvar), taps, new bool[model.Substations.Count], null, new double[model.Buses.Count]);

        Assert.NotEmpty(study);
        Assert.All(study, s =>
        {
            Assert.False(s.Within);
            Assert.True(s.AdvisedTap > -6);
            Assert.True(s.Solved, s.Advice);
            Assert.Contains("regulator u položaj", s.Advice);
        });

        // Within the band, nothing moves.
        var settled = study.Select(s => s.AdvisedTap).ToArray();
        Assert.All(VoltageStudy.Create(model, topology, new BusLoads(kw, kvar), settled, new bool[model.Substations.Count], null, new double[model.Buses.Count]), s =>
        {
            Assert.True(s.Within);
            Assert.False(s.Changes);
            Assert.Equal("Napon je u granicama, ništa ne treba menjati.", s.Advice);
        });
    }

    [Fact]
    public async Task A_request_for_a_connection_is_checked_against_the_winter_peak_and_decided_once()
    {
        var app = Start();
        var engine = app.Services.GetRequiredService<GridHost>().Current;
        var bus = engine.Model.Buses.Single(b => b.Id == "Z16");
        var small = engine.CheckLoad(bus.Index, 50)!;
        Assert.True(small.Fits);
        var large = engine.CheckLoad(bus.Index, 20_000)!;
        Assert.False(large.Fits);
        Assert.InRange(large.Largest, 50, 19_999);
        Assert.NotEqual("", large.Reason);

        var desk = new Connections(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), app.Services.GetRequiredService<GridHost>(), engine,
            app.Services.GetRequiredService<IDbContextFactory<DmsDb>>());
        Assert.False((await desk.AddAsync("Pera", "", "NEMA", ConnectionKind.Charger, 100, "")).Result.Ok);
        var (added, id) = await desk.AddAsync("Pera Perić", "Prva 1", "z16", ConnectionKind.Charger, 20_000, "");
        Assert.True(added.Ok);
        Assert.False((await desk.DecideAsync(id!.Value, true, "")).Ok); // the network first
        Assert.True((await desk.CheckAsync(id.Value)).Ok);
        var row = (await desk.FindAsync(id.Value))!;
        Assert.Equal((ConnectionStatus.Checked, false, "Z16"), (row.Status, row.Fits, row.Station));
        Assert.Contains("punjač sa upravljanjem snagom", row.Conditions);
        Assert.False((await desk.DecideAsync(id.Value, false, "")).Ok);
        Assert.True((await desk.DecideAsync(id.Value, true, row.Conditions)).Ok);
        Assert.False((await desk.DecideAsync(id.Value, false, "kasno")).Ok);
        Assert.Equal(ConnectionStatus.Approved, (await desk.FindAsync(id.Value))!.Status);
    }

    [Fact]
    public async Task A_begun_checklist_must_be_whole_to_finish_and_defects_open_a_repair_order()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var engine = host.Current;
        var database = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        int id;
        await using (var db = await database.CreateDbContextAsync())
        {
            var row = new OrderRow { Scope = engine.Scope, Kind = OrderKind.Inspection, Status = OrderStatus.Working, Title = "Pregled Z14", Element = "Z14", CreatedAt = engine.Snapshot.Time, CreatedBy = "ana" };
            db.Orders.Add(row);
            await db.SaveChangesAsync();
            id = row.Id;
        }
        var orders = new WorkOrders(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), host, engine, app.Services.GetRequiredService<WorkFeed>(), database);
        var order = (await orders.FindAsync(id))!;
        var (items, answers) = (await orders.InspectionAsync(order))!.Value;
        Assert.Equal(WorkOrders.Checklist(engine.Model, "Z14", null).Count, items.Count);
        Assert.Empty(answers);

        Assert.False((await orders.AnswerAsync(id, 1, false, "")).Ok); // a defect needs a word
        Assert.True((await orders.AnswerAsync(id, 0, true, "")).Ok);
        Assert.Contains("Popuni listu pregleda", (await orders.FinishAsync(id, "Pregledano", 2)).Message); // begun, so it has to be whole
        Assert.False((await orders.AnswerAsync(id, items.Count, true, "")).Ok);
        for (var i = 0; i < items.Count; i++)
            Assert.True((await orders.AnswerAsync(id, i, i != 1, i == 1 ? "curi ulje kod ventila" : "")).Ok);
        Assert.True((await orders.AnswerAsync(id, 2, true, "")).Ok); // answered again, still one row

        var finished = await orders.FinishAsync(id, "Pregledano", 2);
        Assert.True(finished.Ok, finished.Message);
        Assert.Contains("otvoren nalog za otklanjanje", finished.Message);
        await using (var db = await database.CreateDbContextAsync())
        {
            var done = await db.Orders.SingleAsync(o => o.Id == id);
            Assert.Contains("nedostataka 1 od", done.Result);
            var repair = await db.Orders.SingleAsync(o => o.Kind == OrderKind.Repair && o.Element == "Z14");
            Assert.Contains("curi ulje kod ventila", repair.Description);
            Assert.Equal(OrderStatus.Open, repair.Status);
            Assert.Equal(items.Count, await db.InspectionAnswers.CountAsync(a => a.OrderId == id));
        }
    }

    [Fact]
    public void Chargers_and_batteries_behind_an_overloaded_section_are_proposed_and_others_are_not()
    {
        var model = SampleGrid.Create();
        var topology = Topology.Trace(model, model.NormalState());
        var at = new DateTime(2026, 1, 14, 18, 0, 0);
        FlexibleResourceRow[] resources =
        [
            new() { Id = 1, Station = "Z14", Name = "Parking", Kind = FlexKind.Charger, Kw = 150, MinKw = 20 },
            new() { Id = 2, Station = "Z12", Name = "Ispred", Kind = FlexKind.Battery, Kw = 100 },
            new() { Id = 3, Station = "I13", Name = "Drugi izvod", Kind = FlexKind.Battery, Kw = 100 },
            new() { Id = 4, Station = "Z15", Name = "Kuća", Kind = FlexKind.Battery, Kw = 10_000 },
        ];
        var proposal = Assert.Single(Flexibility.Propose(model, topology, [new ExpectedOverload(OverloadKind.Line, "Z13-Z14", "Z1", 110, at, 0)], resources));
        Assert.True(proposal.NeedKw > 0);
        // The largest first, and it is enough alone.
        Assert.Equal([4], proposal.Steps.Select(s => s.Resource.Id));
        Assert.True(proposal.Enough);
        Assert.Equal((at.AddMinutes(-15), at + Flexibility.Window), (proposal.From, proposal.To));
        Assert.Equal(130, Flexibility.Relief(resources[0]));

        var behind = Flexibility.Behind(model, topology, new ExpectedOverload(OverloadKind.Line, "Z13-Z14", "Z1", 110, at, 0));
        Assert.Contains("Z14", behind);
        Assert.DoesNotContain("Z12", behind);
        Assert.DoesNotContain("I13", behind);
        var substation = model.Substations[0];
        Assert.Equal(model.Buses.Where(b => !b.IsSource && topology.NodeSubstation[b.Index] == substation.Index).Select(b => b.Id).ToHashSet(),
            Flexibility.Behind(model, topology, new ExpectedOverload(OverloadKind.Transformer, substation.Name, "", 110, at, 0)));
    }
}

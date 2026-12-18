using System.Net;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;
using static SmartGrid.Tests.WebTests;

namespace SmartGrid.Tests;

/// <summary>What another version changes, and how it comes into use.</summary>
public sealed class NetworkVersionTests : AppTest
{
    private static readonly GridModel Sample = SampleGrid.Create();

    internal static NetworkAdministration Networks(WebApplicationFactory<Program> app, AccessGuard guard) => new(guard,
        app.Services.GetRequiredService<GridHost>(), app.Services.GetRequiredService<GridHandover>(),
        app.Services.GetRequiredService<IDbContextFactory<DmsDb>>(), app.Services.GetRequiredService<WorkFeed>());

    /// <summary>The whole way of a version, with another person who approves it. Returns the outcome of the last step.</summary>
    internal static async Task<CommandResult> TakeIntoUseAsync(WebApplicationFactory<Program> app, NetworkAdministration networks, GridModel model, string fileName)
    {
        var imported = await networks.ImportAsync(model, fileName);
        Assert.True(imported.Ok, imported.Message);
        Assert.True((await networks.SubmitAsync(imported.Id, "Nova verzija")).Ok);
        var second = Networks(app, await SignInAsync(app, $"drugi{imported.Id}", Roles.Dispatcher));
        Assert.True((await second.ApproveAsync(imported.Id)).Ok);
        return await networks.ActivateAsync(imported.Id);
    }

    private static GridModel With(string name, Func<Bus, Bus>? bus = null, Func<Branch, Branch>? branch = null, Func<Switch, Switch>? sw = null) => new()
    {
        Name = name, Diagram = Sample.Diagram, NominalKv = Sample.NominalKv, Substations = Sample.Substations, Feeders = Sample.Feeders, Plants = Sample.Plants, Routes = Sample.Routes,
        Buses = [.. Sample.Buses.Select(bus ?? (b => b))], Branches = [.. Sample.Branches.Select(branch ?? (b => b))], Switches = [.. Sample.Switches.Select(sw ?? (s => s))],
    };

    private static GridModel Grown(double kw, string name = SampleGrid.Name) => With(name, b => b.Id == "Z13" ? b with { PeakKw = b.PeakKw + kw } : b);

    [Fact]
    public void The_same_network_has_no_differences()
    {
        var same = NetworkComparison.Create(Sample, SampleGrid.Create());
        Assert.True(same.SameNetwork);
        Assert.True(same.IsEmpty);
        Assert.Equal(same.Before, same.After);
        Assert.NotNull(same.Before.MaxLoading);
        Assert.NotNull(same.Before.MinVoltage);
        Assert.True(NetworkComparison.Create(SampleGrid.CreateWithSupply(), SampleGrid.CreateWithSupply()).IsEmpty);
    }

    [Fact]
    public void Every_kind_of_change_is_named_with_the_old_and_the_new_value()
    {
        var opened = Sample.SwitchById("Z13/Z14");
        var change = NetworkComparison.Create(Sample, With("Nova",
            b => b.Id == "Z13" ? b with { PeakKw = b.PeakKw + 100, Customers = b.Customers + 7 } : b.Id == "Z16" ? b with { X = b.X + 1 } : b,
            b => b.Index == 3 ? b with { LengthKm = 9, Cable = b.Cable with { AmpacityA = 123 } } : b,
            s => s.Index == opened.Index ? s with { Remote = !s.Remote } : s));

        ElementChange Of(ElementGroup group, string id) => Assert.Single(change.Changes, c => c.Group == group && c.Id == id);
        var station = Of(ElementGroup.Station, "Z13");
        var old = Sample.Buses.First(b => b.Id == "Z13");
        Assert.Contains(new FieldChange("Potrošača", $"{old.Customers}", $"{old.Customers + 7}"), station.Fields);
        Assert.False(station.Important);
        Assert.Equal(7, change.After.Customers - change.Before.Customers);
        var section = Of(ElementGroup.Section, Sample.Branches[3].Id);
        Assert.Contains(section.Fields, f => f is { Name: "Dužina (km)", New: "9" });
        Assert.Contains(section.Fields, f => f is { Name: "Dozvoljena struja (A)", New: "123" });
        Assert.True(section.Important);
        var remote = Assert.Single(Of(ElementGroup.Switch, "Z13/Z14").Fields);
        Assert.Equal(("Upravljanje", opened.Remote ? "ručno" : "daljinsko"), (remote.Name, remote.New));
        Assert.Contains(new FieldChange("Naziv", Sample.Name, "Nova"), Of(ElementGroup.Network, "Mreža").Fields);
        Assert.Equal(4, change.Changes.Count);
        Assert.Equal(1, change.Moved);
        // What matters for work comes first.
        Assert.True(change.Changes[0].Important);
        Assert.False(change.Changes[^1].Important);
    }

    /// <summary>Otherwise one corrected number would hide the switch that lost its remote control behind thousands of rows.</summary>
    [Fact]
    public void A_changed_cable_type_is_named_once()
    {
        var cable = Sample.Branches[0].Cable;
        var change = NetworkComparison.Create(Sample, With(Sample.Name, branch: b => b.Cable.Name == cable.Name ? b with { Cable = b.Cable with { AmpacityA = 270 } } : b,
            sw: s => s.Id == "Z13/Z12" ? s with { Remote = !s.Remote } : s));
        Assert.Equal([ElementGroup.Cable, ElementGroup.Switch], change.Changes.Select(c => c.Group));
        Assert.Equal(cable.Name, change.Changes[0].Id);
        Assert.EndsWith($" {Sample.Branches.Count(b => b.Cable.Name == cable.Name)}", change.Changes[0].Name);
        Assert.Equal(new("Dozvoljena struja (A)", $"{cable.AmpacityA}", "270"), Assert.Single(change.Changes[0].Fields));
    }

    [Fact]
    public void The_order_of_rows_means_nothing_and_a_removed_station_is_listed_with_its_sections()
    {
        var less = NetworkChangeTests.NewVersion(withLateral: false);
        var change = NetworkComparison.Create(Sample, less);
        Assert.Equal(["Z17"], change.Changes.Where(c => c.Group == ElementGroup.Station).Select(c => c.Id));
        Assert.Equal(["Z16-Z17", "Z17-I17"], change.Changes.Where(c => c is { Group: ElementGroup.Section, Kind: ElementChangeKind.Removed }).Select(c => c.Id));
        Assert.DoesNotContain(change.Changes, c => c.Group == ElementGroup.Switch);
        Assert.All(change.Changes.Where(c => c.Kind == ElementChangeKind.Removed), c => Assert.True(c.Important));

        var back = NetworkComparison.Create(less, Sample);
        Assert.Contains(back.Changes, c => c is { Group: ElementGroup.Station, Id: "Z17", Kind: ElementChangeKind.Added });
        Assert.DoesNotContain(NetworkComparison.Create(Sample, NetworkChangeTests.NewVersion()).Changes, c => c.Group != ElementGroup.Network);
    }

    [Fact]
    public void Another_network_has_totals_only_and_the_supply_network_is_compared_too()
    {
        var other = NetworkComparison.Create(Sample, LargeGrid.Create());
        Assert.False(other.SameNetwork);
        Assert.Empty(other.Changes);
        Assert.True(other.After.Stations > other.Before.Stations);

        var supply = SampleGrid.CreateWithSupply();
        var added = NetworkComparison.Create(Sample, supply);
        Assert.Equal(supply.Supply!.Buses.Count + supply.Supply.Elements.Count + supply.Supply.Infeeds.Count,
            added.Changes.Count(c => c is { Group: ElementGroup.Supply, Kind: ElementChangeKind.Added }));
        var removed = NetworkComparison.Create(supply, Sample);
        Assert.Equal(added.Changes.Count(c => c.Group == ElementGroup.Supply), removed.Changes.Count(c => c is { Group: ElementGroup.Supply, Kind: ElementChangeKind.Removed }));
    }

    [Fact]
    public async Task A_version_is_used_only_after_somebody_else_has_approved_it()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var admin = Networks(app, await SignInAsync(app, "sefica", Roles.Administrator));
        var other = Networks(app, await SignInAsync(app, "mika", Roles.Administrator));
        var dispatcher = Networks(app, await SignInAsync(app, "ana", Roles.Dispatcher));
        var viewer = Networks(app, await SignInAsync(app, "pera", Roles.Viewer));
        Assert.True((await TakeIntoUseAsync(app, admin, Grown(10, "Prva"), "prva.xlsx")).Ok);

        var old = host.Current;
        var id = (await admin.ImportAsync(Grown(50, "Druga"), "druga.xlsx", [new(MessageLevel.Warning, "Stanice", "Pažnja")])).Id;
        Assert.Same(old, host.Current);
        Assert.False((await admin.ActivateAsync(id)).Ok);
        Assert.False((await other.ApproveAsync(id)).Ok); // nobody has sent it yet
        Assert.False((await admin.SubmitAsync(id, "  ")).Ok);
        Assert.False((await dispatcher.SubmitAsync(id, "Novo")).Ok);
        Assert.Equal(0, await dispatcher.CountWaitingAsync());
        Assert.True((await admin.SubmitAsync(id, "Stanica Z13 ima novog potrošača")).Ok);
        Assert.False((await admin.SubmitAsync(id, "Opet")).Ok);
        Assert.Equal(1, await dispatcher.CountWaitingAsync());

        Assert.Contains("neko drugi", (await admin.ApproveAsync(id)).Message);
        Assert.False((await viewer.ApproveAsync(id)).Ok);
        Assert.Null(await viewer.FindAsync(id));
        Assert.Null(await viewer.ReviewAsync(id));
        Assert.Null(await viewer.ModelAsync(id));
        Assert.False((await other.ActivateAsync(id)).Ok);

        // Sent back with a reason, sent again, approved by a dispatcher.
        Assert.False((await dispatcher.ReturnAsync(id, "")).Ok);
        Assert.True((await dispatcher.ReturnAsync(id, "Proveri snagu")).Ok);
        Assert.False((await other.ApproveAsync(id)).Ok);
        Assert.True((await other.SubmitAsync(id, "Provereno")).Ok);
        Assert.Contains("neko drugi", (await admin.ApproveAsync(id)).Message); // has imported it
        Assert.Contains("neko drugi", (await other.ApproveAsync(id)).Message); // has sent it
        Assert.True((await dispatcher.ApproveAsync(id, "U redu")).Ok);
        Assert.False((await dispatcher.ActivateAsync(id)).Ok);

        // An approval can be taken back before the version is used.
        Assert.True((await dispatcher.ReturnAsync(id, "Ipak ne")).Ok);
        Assert.False((await admin.ActivateAsync(id)).Ok);
        Assert.True((await admin.SubmitAsync(id, "Dogovoreno")).Ok);
        Assert.True((await dispatcher.ApproveAsync(id)).Ok);
        Assert.Same(old, host.Current);
        Assert.True((await admin.ActivateAsync(id)).Ok);
        Assert.Equal("Druga", host.Current.Model.Name);
        Assert.False((await dispatcher.ReturnAsync(id, "Kasno")).Ok);

        var details = (await dispatcher.FindAsync(id))!;
        Assert.True(details.Info.Active);
        Assert.Equal("ana", details.Info.ApprovedBy);
        Assert.Equal("Pažnja", Assert.Single(details.Warnings).Text);
        Assert.Equal([NetworkAction.Imported, NetworkAction.Submitted, NetworkAction.Returned, NetworkAction.Submitted, NetworkAction.Approved,
            NetworkAction.Returned, NetworkAction.Submitted, NetworkAction.Approved, NetworkAction.Activated], details.Log.Select(l => l.Action));
        Assert.Equal("Prva (verzija 1)", details.Log[^1].FromName);
        // The network in use is compared with what it replaced.
        Assert.Equal("Prva (verzija 1)", (await dispatcher.ReviewAsync(id))!.With);
    }

    [Fact]
    public async Task The_previous_network_comes_back_without_waiting_and_an_approval_is_lost_when_the_network_changes()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var admin = Networks(app, await SignInAsync(app, "sefica", Roles.Administrator));
        var dispatcher = Networks(app, await SignInAsync(app, "ana", Roles.Dispatcher));
        Assert.True((await TakeIntoUseAsync(app, admin, Grown(10, "Prva"), "1.xlsx")).Ok);
        var waiting = (await admin.ImportAsync(Grown(20, "Čeka"), "2.xlsx")).Id;
        var approved = (await admin.ImportAsync(Grown(30, "Odobrena"), "3.xlsx")).Id;
        foreach (var id in new[] { waiting, approved }) Assert.True((await admin.SubmitAsync(id, "Izmena")).Ok);
        Assert.True((await dispatcher.ApproveAsync(approved)).Ok);
        Assert.True((await TakeIntoUseAsync(app, admin, Grown(40, "Druga"), "4.xlsx")).Ok);

        // Both were compared with a network that is no longer in use.
        Assert.Contains("poređenje više ne važi", (await dispatcher.ApproveAsync(waiting)).Message);
        Assert.Contains("poređenje više ne važi", (await admin.ActivateAsync(approved)).Message);
        Assert.Equal("Druga", host.Current.Model.Name);
        Assert.True((await admin.SubmitAsync(approved, "Izmena, ponovo")).Ok);
        Assert.False((await admin.ActivateAsync(approved)).Ok);
        Assert.True((await dispatcher.ApproveAsync(approved)).Ok);

        var first = (await admin.ListAsync()).Versions.Single(v => v.Previous);
        Assert.Equal("Prva", first.Name);
        Assert.True(first.CanActivate);
        Assert.False((await dispatcher.ReturnAsync(first.Id, "Ne")).Ok);
        Assert.False((await admin.SubmitAsync(first.Id, "Ne treba")).Ok);
        Assert.False((await dispatcher.ActivateAsync(first.Id)).Ok);
        Assert.True((await admin.ActivateAsync(first.Id)).Ok);
        Assert.Equal("Prva", host.Current.Model.Name);
        Assert.Equal("Druga", (await admin.ListAsync()).Versions.Single(v => v.Previous).Name);

        // Survives a restart.
        await app.DisposeAsync();
        app = Start();
        admin = Networks(app, await OpenPageAsync(app, "sefica"));
        var second = (await admin.ListAsync()).Versions.Single(v => v.Previous);
        Assert.Equal("Druga", second.Name);
        Assert.True((await admin.ActivateAsync(second.Id)).Ok);
        Assert.Equal("Druga", app.Services.GetRequiredService<GridHost>().Current.Model.Name);
    }

    [Fact]
    public async Task Only_the_very_first_network_may_be_prepared_by_one_person()
    {
        var app = Start();
        var admin = Networks(app, await SignInAsync(app, "sefica", Roles.Administrator));
        Assert.True((await admin.ListAsync()).First);
        var id = (await admin.ImportAsync(Grown(10, "Prva"), "1.xlsx")).Id;
        Assert.False((await admin.ActivateAsync(id)).Ok); // the steps are still the same
        Assert.True((await admin.SubmitAsync(id, "Početak")).Ok);
        Assert.True((await admin.ApproveAsync(id)).Ok);
        Assert.True((await admin.ActivateAsync(id)).Ok);

        Assert.False((await admin.ListAsync()).First);
        // Not even by going back to the sample.
        Assert.True((await admin.ActivateAsync(null)).Ok);
        Assert.False((await admin.ListAsync()).First);
        var next = (await admin.ImportAsync(Grown(20, "Druga"), "2.xlsx")).Id;
        Assert.True((await admin.SubmitAsync(next, "Izmena")).Ok);
        Assert.False((await admin.ApproveAsync(next)).Ok);
    }

    [Fact]
    public async Task Records_that_would_lose_their_element_are_named_and_the_files_can_be_taken()
    {
        var app = Start();
        var (admin, password) = (Networks(app, await SignInAsync(app, "sefica", Roles.Administrator)), NewPassword());
        await SignInAsync(app, "ana", Roles.Dispatcher, password: password);
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContextAsync())
        {
            var scope = app.Services.GetRequiredService<GridHost>().Current.Scope;
            db.Assets.Add(new() { Scope = scope, Code = "TS-17", Element = "Z17" });
            db.Assets.Add(new() { Scope = scope, Code = "TS-13", Element = "Z13" });
            db.Assets.Add(new() { Scope = scope, Code = "STARO", Element = "Z17", Status = AssetStatus.Retired });
            db.MeteringPoints.Add(new() { Number = "1", Station = "Z17" });
            await db.SaveChangesAsync();
        }
        var id = (await admin.ImportAsync(NetworkChangeTests.NewVersion(withLateral: false), "manja.xlsx")).Id;
        var review = (await admin.ReviewAsync(id))!;
        Assert.Equal(["Oprema (1): TS-17", "Merna mesta: 1"], review.Records);
        Assert.NotNull(review.Change);

        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await PostLoginAsync(client, "ana", password)).StatusCode);
        using (var book = new XLWorkbook(await client.GetStreamAsync($"/uvoz/{id}/izmene.xlsx")))
            Assert.Contains(book.Worksheet("Izmene").RowsUsed(), r => r.Cell(2).GetString() == "Z17" && r.Cell(4).GetString() == "Uklonjeno");
        var file = ExcelNetwork.Import(await client.GetStreamAsync($"/uvoz/{id}/mreza.xlsx"), "x");
        Assert.DoesNotContain(file.Model!.Buses, b => b.Id == "Z17");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/uvoz/999/izmene.xlsx")).StatusCode);
        Assert.Contains("Verzije mreže", await client.GetStringAsync("/uvoz"));
        Assert.Contains("Verzija mreže " + id, WebUtility.HtmlDecode(await client.GetStringAsync($"/uvoz/{id}")));
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/uvoz/aktivna.xlsx")).StatusCode);
    }

    /// <summary>A database from before the approvals keeps its network, and what it once used counts as approved.</summary>
    [Fact]
    public async Task Networks_imported_before_the_approvals_stay_in_use()
    {
        await using (var db = OpenDatabase())
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(db.Database.GetMigrations().Single(m => m.EndsWith("_FieldCrews")));
            foreach (var (name, active) in new[] { ("Stara", false), ("Sadašnja", true) })
            {
                var json = System.Text.Json.JsonSerializer.Serialize(Grown(5, name));
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "Networks" ("Name", "FileName", "ImportedAt", "ImportedBy", "Stations", "Active", "Json") VALUES ({name}, 'x.xlsx', CURRENT_TIMESTAMP, 'sefica', 28, {active}, {json})
                    """);
            }
        }
        var app = Start();
        Assert.Equal("Sadašnja", app.Services.GetRequiredService<GridHost>().Current.Model.Name);
        var admin = Networks(app, await SignInAsync(app, "sefica", Roles.Administrator));
        var list = await admin.ListAsync();
        Assert.False(list.First);
        Assert.All(list.Versions, v => Assert.Equal(NetworkStatus.Approved, v.Status));
        var old = list.Versions.Single(v => !v.Active);
        Assert.True(old.CanSubmit);
        Assert.False(old.CanActivate);
        Assert.Null(await admin.ReviewAsync(list.Versions.Single(v => v.Active).Id));

        Assert.True((await TakeIntoUseAsync(app, admin, Grown(60, "Nova"), "nova.xlsx")).Ok);
        Assert.Equal("Sadašnja", (await admin.ListAsync()).Versions.Single(v => v.Previous).Name);
    }
}

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Scada;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;
using static SmartGrid.Tests.WebTests;

namespace SmartGrid.Tests;

/// <summary>Modes of operation in the real application. The "real" equipment is a simulator outside of it.</summary>
public sealed class ScadaWebTests : AppTest
{
    private static readonly GridModel Sample = SampleGrid.Create();
    private static readonly int Tagged = Sample.SwitchById("I13/I14").Index;
    private static readonly int Opened = Sample.SwitchById("Z13/Z16").Index;

    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();

    private static ScadaAdministration Scada(WebApplicationFactory<Program> app, AccessGuard guard) =>
        new(guard, Get<GridHost>(app), Get<GridStore>(app), Get<GridHandover>(app), Get<ScadaService>(app), Get<IDbContextFactory<DmsDb>>(app));

    private static async Task<GridSnapshot> UntilAsync(GridHost host, Func<GridSnapshot, bool> condition, string what)
    {
        for (var i = 0; i < 400; i++, await Task.Delay(50))
            if (host.Current.Snapshot is var s && condition(s)) return s;
        Assert.Fail($"Not reached: {what}. {string.Join(" | ", host.Current.Snapshot.Events.Take(8).Select(e => e.Text))}");
        return null!;
    }

    private static bool Complete(GridSnapshot s) => s.Live is { Links.Count: > 0 } live && live.Links.All(l => l.Connected) && live.Positions.All(p => p != PositionQuality.Unknown);

    /// <summary>Equipment reachable through the network, and the list of signals that describes it.</summary>
    private static (FieldSimulator Field, ScadaConfig Config) Equipment(bool[]? closed = null)
    {
        var config = ScadaConfig.Propose(Sample);
        var field = new FieldSimulator(FieldMap.Create(config, Sample, trial: true).Map!, closed ?? Sample.NormalState());
        return (field, config with { Connections = [.. config.Connections.Select((c, i) => c with { Host = "127.0.0.1", Port = field.Ports[i] })] });
    }

    [Fact]
    public async Task Command_sent_just_before_a_crash_is_not_forgotten()
    {
        var app = Start();
        var host = Get<GridHost>(app);
        Assert.True((await Scada(app, await SignInAsync(app, "admin2", Roles.Administrator)).SetModeAsync(OperatingMode.Trial)).Ok);
        await UntilAsync(host, Complete, "all positions");
        host.Current.SetControl(true, "ana");
        Assert.True(host.Current.Operate(Opened, false, "ana").Ok);
        await UntilAsync(host, s => !s.Closed[Opened], "opened");
        app.Dispose();

        async Task<DmsDb> OpenAsync(WebApplicationFactory<Program> from) => await Get<IDbContextFactory<DmsDb>>(from).CreateDbContextAsync();
        app = Start();
        await using (var db = await OpenAsync(app))
        {
            var row = Assert.Single(await db.Commands.ToListAsync());
            Assert.Equal((OperatingMode.Trial, "Z13/Z16", false, "ana"), (row.Mode, row.Switch, row.Close, row.User));
            Assert.NotNull(row.EndedAt);
            // As if the computer had stopped between writing the command down and saving the state.
        }
        app.Dispose();
        await using (var db = OpenDatabase())
        {
            db.Commands.Add(new CommandRow { Mode = OperatingMode.Trial, CommandId = 900, Switch = "I13/I14", User = "ana", Time = GridStore.Now, RecordedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        app = Start();
        var snapshot = Get<GridHost>(app).Current.Snapshot;
        Assert.Contains(snapshot.Events, e => e.Text.Contains("I13/I14 nije potvrđena"));
        Assert.Empty(snapshot.Live!.Pending);
        Assert.True(Get<GridHost>(app).Current.PrepareSave().State.NextId > 900);
        for (var i = 0; i < 100; i++, await Task.Delay(50))
        {
            await using var db = await OpenAsync(app);
            if (await db.Commands.AllAsync(c => c.EndedAt != null)) return;
        }
        Assert.Fail("The command stays open for ever.");
    }

    /// <summary>On PostgreSQL the second start is the standby taking over, on SQLite the same server starting again.</summary>
    [Fact]
    public async Task Server_stopped_while_a_command_is_on_its_way_does_not_send_it_again()
    {
        var (field, config) = Equipment();
        await using var _ = field;
        field.MoveTime = TimeSpan.FromSeconds(3);
        var app = Start();
        var host = Get<GridHost>(app);
        var scada = Scada(app, await SignInAsync(app, "admin", Roles.Administrator));
        Assert.True((await scada.ImportAsync(config, "signali.xlsx")).Ok);
        Assert.True((await scada.SetModeAsync(OperatingMode.Live)).Ok);
        await UntilAsync(host, Complete, "positions");
        host.Current.SetControl(true, "ana");
        Assert.True(host.Current.Operate(Opened, false, "ana").Ok);
        for (var i = 0; i < 100 && field.Log.Count == 0; i++) await Task.Delay(50);
        Assert.True(field.IsClosed(Opened), "the switch moved before the server stopped");
        app.Dispose();

        app = Start();
        host = Get<GridHost>(app);
        var s = await UntilAsync(host, x => Complete(x) && !x.Closed[Opened], "the position reported after the move");
        Assert.Equal(["Z13/Z16 isključi"], field.Log);
        Assert.Empty(s.Live!.Pending);
        Assert.Contains(s.Events, e => e.Text.Contains("Z13/Z16 nije potvrđena pre zaustavljanja"));
    }

    [Fact]
    public async Task Only_an_administrator_can_connect_the_equipment()
    {
        var app = Start();
        var scada = Scada(app, await SignInAsync(app, "ana", Roles.Dispatcher));
        Assert.False((await scada.SetModeAsync(OperatingMode.Trial)).Ok);
        Assert.False((await scada.ImportAsync(ScadaConfig.Propose(Sample), "x")).Ok);
        Assert.False((await scada.DisturbAsync(_ => new(true, ""))).Ok);
        Assert.Equal(OperatingMode.Simulation, Get<GridHost>(app).World.Mode);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        foreach (var path in new[] { "/scada", "/scada/spisak.xlsx", "/scada/predlog.xlsx" })
            Assert.Equal(System.Net.HttpStatusCode.Redirect, (await client.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task Real_work_keeps_its_state_apart_from_the_simulation_and_survives_a_restart()
    {
        var closed = Sample.NormalState();
        closed[Opened] = false;
        var (field, config) = Equipment(closed);
        await using var _ = field;
        var app = Start();
        var host = Get<GridHost>(app);
        var scada = Scada(app, await SignInAsync(app, "admin", Roles.Administrator));
        host.Current.SetTag(Tagged, "Vežba", "ana"); // in the simulation

        Assert.Contains("spisak", (await scada.SetModeAsync(OperatingMode.Live)).Message);
        Assert.False((await scada.ImportAsync(config with { Signals = [config.Signals[0] with { Element = "X" }] }, "x.xlsx")).Ok);
        Assert.True((await scada.ImportAsync(config, "signali.xlsx")).Ok);
        Assert.True((await scada.SetModeAsync(OperatingMode.Live)).Ok);

        var s = await UntilAsync(host, Complete, "positions");
        Assert.False(s.Closed[Opened]);
        Assert.False(s.Live!.Trial);
        Assert.False(s.Live.ControlEnabled);
        Assert.Null(s.Tags[Tagged]);
        Assert.InRange((DateTime.Now - s.Time).TotalSeconds, -1, 10);
        host.Current.SetTag(Tagged, "Pravi radovi", "ana");
        Assert.True(host.Current.SetControl(true, "admin").Ok);
        Assert.True(host.Current.Operate(Opened, true, "ana").Ok);
        await UntilAsync(host, x => x.Closed[Opened], "closed by a command");
        Assert.True(field.IsClosed(Opened));
        await app.DisposeAsync();

        app = Start();
        host = Get<GridHost>(app);
        Assert.Equal(OperatingMode.Live, host.World.Mode);
        s = await UntilAsync(host, Complete, "positions after restart");
        Assert.Equal("Pravi radovi", s.Tags[Tagged]);
        Assert.True(s.Closed[Opened]);

        // The trial has nothing of it, and the simulation continues where it was left.
        scada = Scada(app, await SignInAsync(app, "admin2", Roles.Administrator));
        Assert.True((await scada.SetModeAsync(OperatingMode.Trial)).Ok);
        Assert.Null((await UntilAsync(host, Complete, "trial")).Tags[Tagged]);
        Assert.True(Get<ScadaService>(app).Session!.Simulator is not null);
        Assert.True((await scada.SetModeAsync(OperatingMode.Simulation)).Ok);
        Assert.Equal("Vežba", host.Current.Snapshot.Tags[Tagged]);
        Assert.Null(host.Current.Snapshot.Live);
        Assert.True((await scada.SetModeAsync(OperatingMode.Live)).Ok);
        Assert.Equal("Pravi radovi", host.Current.Snapshot.Tags[Tagged]);
        Assert.False(host.Current.Snapshot.Live!.ControlEnabled); // has to be allowed again
        Assert.DoesNotContain(host.Current.Snapshot.Events, e => e.Text.Contains("Vežba"));

        await app.DisposeAsync();
        app = Start();
        await using var db = await Get<IDbContextFactory<DmsDb>>(app).CreateDbContextAsync();
        Assert.Equal(OperatingMode.Simulation, (await db.Events.SingleAsync(e => e.Text.Contains("Vežba"))).Mode);
        Assert.Equal(OperatingMode.Live, (await db.Events.SingleAsync(e => e.Text.Contains("Pravi radovi"))).Mode);
        Assert.Equal(3, await db.States.CountAsync());
    }

    [Fact]
    public async Task Network_is_replaced_during_real_work_only_when_the_signals_fit_it()
    {
        var (field, config) = Equipment();
        await using var _ = field;
        var app = Start();
        var host = Get<GridHost>(app);
        var guard = await SignInAsync(app, "admin", Roles.Administrator);
        var scada = Scada(app, guard);
        Assert.True((await scada.ImportAsync(config, "signali.xlsx")).Ok);
        Assert.True((await scada.SetModeAsync(OperatingMode.Live)).Ok);
        await UntilAsync(host, Complete, "positions");
        host.Current.SetTag(Tagged, "Radovi", "ana");

        var networks = NetworkVersionTests.Networks(app, guard);
        var refused = await NetworkVersionTests.TakeIntoUseAsync(app, networks, LargeGrid.Create(), "velika.xlsx");
        Assert.Contains("Spisak signala ne odgovara", refused.Message);
        Assert.Contains(networks.Preview(LargeGrid.Create()).Blockers, b => b.Contains("Spisak signala"));

        // A new version of the same network, where one station has grown.
        var version = new GridModel
        {
            Name = "Nova verzija", Diagram = Sample.Diagram, NominalKv = Sample.NominalKv, Branches = Sample.Branches, Switches = Sample.Switches,
            Substations = Sample.Substations, Feeders = Sample.Feeders, Plants = Sample.Plants, Buses = [.. Sample.Buses.Select(b => b.Id == "Z13" ? b with { PeakKw = b.PeakKw + 100 } : b)],
        };
        Assert.True((await NetworkVersionTests.TakeIntoUseAsync(app, networks, version, "nova.xlsx")).Ok);
        Assert.Equal(OperatingMode.Live, host.World.Mode);
        Assert.Equal("Radovi", (await UntilAsync(host, Complete, "connected again")).Tags[Tagged]);

        // A list without some commands: those switches are then operated by crews.
        var fewer = config with { Signals = [.. config.Signals.Where(s => s.Kind != SignalKind.Command || s.Element != "Z13/Z16")] };
        Assert.True((await scada.ImportAsync(fewer, "manje.xlsx")).Ok);
        var s = await UntilAsync(host, Complete, "connected with the new list");
        Assert.False(host.Current.Model.Switches[Opened].Remote);
        Assert.True(host.World.Network.Switches[Opened].Remote);
        Assert.Equal("Radovi", s.Tags[Tagged]);

        // While the simulation runs another network, the ban in the real one is not forgotten.
        Assert.True((await scada.SetModeAsync(OperatingMode.Simulation)).Ok);
        Assert.True((await networks.ActivateAsync(null)).Ok);
        Assert.True((await scada.SetModeAsync(OperatingMode.Live)).Ok);
        Assert.Equal("Radovi", host.Current.Snapshot.Tags[Tagged]);
    }

    [Fact]
    public async Task Unreachable_equipment_does_not_stop_the_application()
    {
        var (field, config) = Equipment();
        await field.DisposeAsync();
        var app = Start();
        var host = Get<GridHost>(app);
        var scada = Scada(app, await SignInAsync(app, "admin", Roles.Administrator));
        Assert.True((await scada.ImportAsync(config, "signali.xlsx")).Ok);
        Assert.True((await scada.SetModeAsync(OperatingMode.Live)).Ok);
        var s = await UntilAsync(host, x => x.Alarms.Any(a => a.Text.StartsWith("Nema veze")), "alarm");
        host.Current.SetControl(true, "admin");
        Assert.False(host.Current.Operate(Opened, false, "ana").Ok);
        await UntilAsync(host, x => x.Live!.Links.All(l => l.Reason!.Contains("odbija")), "reason");
        Assert.True((await scada.SetModeAsync(OperatingMode.Simulation)).Ok);
    }
}

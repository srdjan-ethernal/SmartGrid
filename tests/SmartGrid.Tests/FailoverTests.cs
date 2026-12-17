using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Data;

namespace SmartGrid.Tests;

/// <summary>Two servers of one region on a shared PostgreSQL database.</summary>
[Collection(RealTime.Name)]
public sealed class FailoverTests : AppTest
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(3);

    private sealed class Factory(Func<DmsDb> open) : IDbContextFactory<DmsDb>
    {
        public DmsDb CreateDbContext() => open();
    }

    /// <summary>An empty region database, with nobody controlling it.</summary>
    private string Database()
    {
        Start().Dispose();
        return ConnectionTo("test");
    }

    private static Standby Standby(ControlLease lease, bool automatic = true, string? key = null) =>
        new(lease, new FailoverOptions(true, automatic, key, lease.Duration), "", NullLogger.Instance);

    [PostgresFact]
    public async Task Standby_waits_while_the_active_server_runs_and_takes_over_at_once_after_a_planned_stop()
    {
        var active = Start();
        var lease = new ControlLease(ConnectionTo("test"), "rezervni", "", Short);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var waiting = Standby(lease).WaitForControlAsync(null, stop.Token);

        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.False(waiting.IsCompleted, "the standby took over from a server that still runs");
        var info = await lease.ReadAsync(stop.Token);
        Assert.Equal((1L, false), (info!.Epoch, info.Expired));

        var watch = Stopwatch.StartNew();
        active.Dispose();
        await waiting;
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took over after {watch.Elapsed}");
        Assert.Equal(2, lease.Epoch);
    }

    [PostgresFact]
    public async Task Server_that_stopped_answering_loses_the_right_and_cannot_record_a_command_or_save()
    {
        var connection = Database();
        var old = new ControlLease(connection, "prvi", "", Short);
        Assert.True(await old.TryTakeAsync(default));
        var next = new ControlLease(connection, "drugi", "", Short);
        Assert.False(await next.TryTakeAsync(default));

        // The first server is frozen: it does not renew the right.
        var watch = Stopwatch.StartNew();
        await Standby(next).WaitForControlAsync(null, new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);
        Assert.InRange(watch.Elapsed, Short - TimeSpan.FromSeconds(1), Short + TimeSpan.FromSeconds(4));
        Assert.Equal(old.Epoch + 1, next.Epoch);
        Assert.False(await old.RenewAsync(default));

        var model = SampleGrid.Create();
        var world = new GridWorld(new GridEngine(model, new DateTime(2026, 1, 15, 18, 0, 0), warmUp: false), model, null);
        var command = new PendingCommand(1, model.SwitchById("Z13/Z16").Index, false, GridStore.Now, "ana", 0, 0);
        var factory = new Factory(() => OpenDatabase());
        var stale = new GridStore(factory, NullLogger<GridStore>.Instance, old);
        await Assert.ThrowsAsync<LeaseLostException>(() => stale.RecordCommandAsync(world, command, default));
        await Assert.ThrowsAsync<LeaseLostException>(() => stale.SaveAsync(world.Engine.PrepareSave(), default));

        var current = new GridStore(factory, NullLogger<GridStore>.Instance, next);
        await current.RecordCommandAsync(world, command, default);
        await current.SaveAsync(world.Engine.PrepareSave(), default);
        await using var db = OpenDatabase();
        Assert.Single(await db.Commands.ToListAsync());
        Assert.Single(await db.States.ToListAsync());
    }

    [PostgresFact]
    public async Task Server_at_another_location_takes_over_only_when_the_duty_officer_approves()
    {
        var connection = Database();
        var old = new ControlLease(connection, "server A", "Beograd", Short);
        Assert.True(await old.TryTakeAsync(default));
        var lease = new ControlLease(connection, "server B", "Novi Sad", Short);
        var standby = Standby(lease, automatic: false, key: "kljuc-za-probu-1");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var waiting = standby.WaitForControlAsync("http://127.0.0.1:0", stop.Token);

        await Task.Delay(Short + TimeSpan.FromSeconds(3));
        Assert.False(waiting.IsCompleted, "took over from another location by itself");
        Assert.True((await lease.ReadAsync(stop.Token))!.Expired);
        Assert.Contains("nije ispravan", standby.Approve("pogresan-kljuc-123", "Marko"));
        Assert.Contains("odobreno", standby.Approve("kljuc-za-probu-1", "Marko"));
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(("Marko", old.Epoch + 1), (standby.ApprovedBy, lease.Epoch));
    }

    /// <summary>A copy of a large database before a new version takes longer than the right lasts.</summary>
    [PostgresFact]
    public async Task Right_is_kept_during_long_work_before_the_start_and_the_work_stops_when_it_is_lost()
    {
        var connection = Database();
        var (first, second) = (new ControlLease(connection, "prvi", "", Short), new ControlLease(connection, "drugi", "", Short));
        Assert.True(await first.TryTakeAsync(default));
        await first.HoldAsync(async cancel =>
        {
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(1000, cancel);
                Assert.False(await second.TryTakeAsync(default));
            }
        }, default);

        await Assert.ThrowsAsync<LeaseLostException>(() => first.HoldAsync(async cancel =>
        {
            await using (var db = OpenDatabase()) await db.ControlLeases.ExecuteUpdateAsync(u => u.SetProperty(l => l.Holder, "neko drugi"));
            await Task.Delay(TimeSpan.FromSeconds(30), cancel);
        }, default));
    }

    /// <summary>An open browser keeps the host busy until its time is up, and then it stops everything else with a cancelled token.</summary>
    [Fact]
    public async Task Last_state_is_saved_and_the_right_given_up_even_when_the_time_for_stopping_has_run_out()
    {
        var app = Start();
        var late = new CancellationToken(canceled: true);
        app.Services.GetRequiredService<SmartGrid.Web.Regions.IAuditLog>().Audit("proba", "zapis u poslednjem trenutku");
        var services = app.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().ToList();
        await services.OfType<GridPersistence>().Single().StopAsync(late);
        foreach (var keeper in services.OfType<ControlLeaseKeeper>()) await keeper.StopAsync(late);
        await using var db = OpenDatabase();
        Assert.True(await db.Events.AnyAsync(e => e.Text == "zapis u poslednjem trenutku"));
        if (Server is not null) Assert.True((await new ControlLease(ConnectionTo("test"), "x", "", Short).ReadAsync(default))!.Expired);
    }

    [PostgresFact]
    public async Task A_new_server_takes_the_right_and_keeps_it_while_it_runs()
    {
        var app = Start();
        var lease = new ControlLease(ConnectionTo("test"), "proba", "", Short);
        await Task.Delay(TimeSpan.FromSeconds(1));
        var info = (await lease.ReadAsync(default))!;
        Assert.False(info.Expired);
        Assert.False(await lease.TryTakeAsync(default));
        app.Dispose();
        Assert.True((await lease.ReadAsync(default))!.Expired);
    }
}

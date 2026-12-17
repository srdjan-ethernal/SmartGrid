using System.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Upkeep;

namespace SmartGrid.Tests;

/// <summary>When a server may begin to control a region that has a database at each of two locations.</summary>
public sealed class SiteRulesTests
{
    private static readonly TimeSpan Right = TimeSpan.FromSeconds(15);
    private static readonly DateTime Noon = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);

    private static SiteRules At(string location, bool witness = true, bool automatic = true) => new(location, Right, witness, automatic);

    /// <param name="ended">Seconds since the right ended, negative while it lasts.</param>
    private static LeaseInfo Lease(string location, double ended, string? offeredTo = null) =>
        new("x", "server " + location, location, 7, Noon.AddHours(-1), Noon.AddSeconds(-ended), ended >= 0, offeredTo);

    private static SiteView Copy(LeaseInfo? lease) => new(true, 0, lease, Noon);
    private static SiteView First(LeaseInfo? lease, int timeline = 1) => new(false, timeline, lease, Noon);
    private static SiteVote Vote(string location, double ended) => new(location, Noon.AddSeconds(-ended), ended >= 0);
    private static TimeSpan Sec(double seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void Copy_never_takes_over_while_the_other_location_is_seen_to_work()
    {
        var copy = Copy(Lease("A", 600));
        Assert.Equal(SiteStep.Wait, At("B").Copy(copy, Sec(600), First(Lease("A", -10)), true, Vote("A", 5)).Step);
        Assert.Equal(SiteStep.Wait, At("B").Copy(copy, Sec(600), null, true, Vote("A", -10)).Step);
        // Not even when people ask for it: the answer is to wait, so there is nothing to approve.
        Assert.Equal(SiteStep.Wait, At("B", witness: false).Copy(copy, Sec(600), First(Lease("A", -10)), false, null).Step);
    }

    [Fact]
    public void Copy_takes_over_by_itself_only_after_a_silence_longer_than_the_right_and_with_the_third_place()
    {
        var (rules, copy) = (At("B"), Copy(Lease("A", 5)));
        Assert.Equal(SiteStep.Wait, rules.Copy(copy, Right, null, true, Vote("A", 1)).Step);
        Assert.Equal(SiteStep.Take, rules.Copy(copy, rules.SilenceWithWitness, null, true, Vote("A", 1)).Step);
        Assert.Equal(SiteStep.Ask, rules.Copy(copy, rules.SilenceWithWitness, null, false, null).Step);
        Assert.Equal(SiteStep.Wait, At("B", automatic: false).Copy(copy, rules.SilenceWithWitness, null, true, Vote("A", 1)).Step);
        Assert.Equal(SiteStep.Ask, At("B", automatic: false).Copy(copy, rules.SilenceWithPeople, null, true, Vote("A", 1)).Step);
        // Without the third place it never happens without people, whatever the setting.
        Assert.Equal(SiteStep.Wait, At("B", witness: false).Copy(copy, Sec(74), null, false, null).Step);
        Assert.Equal(SiteStep.Ask, At("B", witness: false).Copy(copy, Sec(3600), null, false, null).Step);
        // The copy stopped long before the other location did, so it misses data.
        Assert.Equal(SiteStep.Ask, rules.Copy(Copy(Lease("A", 300)), Sec(300), null, true, Vote("A", 1)).Step);
        Assert.Equal(SiteStep.Wait, rules.Copy(Copy(null), Sec(3600), null, true, null).Step);
    }

    [Fact]
    public void Handed_over_control_is_taken_at_once_by_the_location_it_was_handed_to_and_returns_if_it_does_not()
    {
        var offer = Lease("A", 1, offeredTo: "B");
        Assert.Equal(SiteStep.Take, At("B", witness: false).Copy(Copy(offer), TimeSpan.Zero, First(offer), false, null).Step);
        Assert.Equal(SiteStep.Wait, At("C", witness: false).Copy(Copy(offer), TimeSpan.Zero, First(offer), false, null).Step);
        Assert.Equal(SiteStep.Wait, At("A").Main(First(offer), Copy(offer), true, Vote("A", 1)).Step);
        var late = Lease("A", 121, offeredTo: "B");
        Assert.Equal(SiteStep.Wait, At("B", witness: false).Copy(Copy(late), Sec(1), First(late), false, null).Step);
        Assert.Equal(SiteStep.Take, At("A").Main(First(late), Copy(late), true, Vote("A", 1)).Step);
    }

    [Fact]
    public void Database_left_behind_is_never_used_again_and_an_ordinary_restart_goes_on()
    {
        var own = First(Lease("A", 3600));
        // The other location took over while this one was away.
        foreach (var ended in new[] { -10.0, 3000 })
            Assert.Equal(SiteStep.Wait, At("A").Main(own, First(Lease("B", ended), timeline: 2), true, Vote("B", ended)).Step);
        Assert.Equal(SiteStep.Wait, At("A").Main(own, null, true, Vote("B", -10)).Step);
        Assert.Equal(SiteStep.Ask, At("A").Main(own, null, true, Vote("B", 3000)).Step);
        Assert.Equal(SiteStep.Ask, At("A").Main(own, null, false, null).Step);
        Assert.Equal(SiteStep.Ask, At("A", witness: false).Main(own, null, false, null).Step);
        // Two main databases with nothing in common.
        Assert.Equal(SiteStep.Wait, At("A").Main(own, First(Lease("B", 3000)), true, Vote("A", 3000)).Step);

        Assert.Equal(SiteStep.Take, At("A").Main(own, Copy(Lease("A", 3600)), false, null).Step);
        Assert.Equal(SiteStep.Take, At("A").Main(own, null, true, Vote("A", 3600)).Step);
        Assert.Equal(SiteStep.Take, At("A", witness: false).Main(First(Lease("A", 30)), null, false, null).Step);
        Assert.Equal(SiteStep.Take, At("A").Main(First(null), null, false, null).Step);
        Assert.Equal(SiteStep.Wait, At("A").Main(First(Lease("A", -5)), Copy(Lease("A", -2)), true, Vote("A", -5)).Step);
    }

    /// <summary>The two sides measure time apart, so the limits have to leave room between them.</summary>
    [Fact]
    public void Copy_waits_longer_than_the_other_location_could_still_go_on()
    {
        var rules = At("B");
        Assert.True(rules.SilenceWithWitness > Right * 1.2);
        Assert.True(rules.SilenceWithPeople > rules.OwnRestart + Right);
        Assert.True(rules.OfferReturns > rules.OfferHolds + TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Wrong_settings_stop_the_start()
    {
        static SiteOptions? Read(params (string, string)[] values) =>
            SiteOptions.Read(new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => KeyValuePair.Create(v.Item1, (string?)v.Item2))).Build());
        Assert.Null(Read(("Node:Location", "A")));
        Assert.Throws<InvalidOperationException>(() => Read(("Failover:Witness", "x")));
        Assert.Throws<InvalidOperationException>(() => Read(("Failover:Peer", "x"), ("Failover:Key", "kljuc-za-probu-1")));
        Assert.Throws<InvalidOperationException>(() => Read(("Failover:Peer", "x"), ("Node:Location", "A")));
        Assert.Throws<InvalidOperationException>(() => Read(("Failover:Peer", "x"), ("Failover:Key", "kljuc-za-probu-1"), ("Node:Location", "A|B")));
        Assert.Equal("SVE", Read(("Failover:Peer", "x"), ("Failover:Key", "kljuc-za-probu-1"), ("Node:Location", "A"))!.Area);
    }
}

/// <summary>The same with real databases.</summary>
[Collection(RealTime.Name)]
public sealed class SecondSiteTests(Xunit.Abstractions.ITestOutputHelper output) : AppTest
{
    private const string Key = "kljuc-za-probu-1", Nowhere = "Host=127.0.0.1;Port=1;Username=x;Database=x";
    private const double Right = 5;

    private TwoSites? _sites;

    protected override void Cleanup() => _sites?.Dispose();

    private WebApplicationFactory<Program> StartAt(bool copy, bool witness) => Start("proba", b =>
    {
        b.UseSetting("Database:Connection", copy ? _sites!.Copy : _sites!.Main);
        b.UseSetting("Node:Name", copy ? "server B" : "server A");
        b.UseSetting("Node:Location", copy ? "Novi Sad" : "Beograd");
        b.UseSetting("Failover:Peer", copy ? _sites.Main : _sites.Copy);
        b.UseSetting("Failover:Key", Key);
        b.UseSetting("Failover:LeaseSeconds", Right.ToString());
        if (witness) b.UseSetting("Failover:Witness", ConnectionTo("glas"));
    });

    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();

    private static async Task UntilAsync(Func<bool> done, double seconds, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(watch.Elapsed.TotalSeconds < seconds, what);
            await Task.Delay(100);
        }
    }

    private static DmsDb Open(string connection) => new PostgresDb(new DbContextOptionsBuilder<PostgresDb>().UseNpgsql(connection).Options);

    [TwoSitesFact]
    public async Task Planned_handover_loses_nothing_and_the_old_location_stays_out_until_it_is_made_a_copy()
    {
        _sites = new();
        var a = StartAt(copy: false, witness: true);
        var b = Task.Run(() => StartAt(copy: true, witness: true));
        await UntilAsync(() => Get<SecondSite>(a).Status is { Obstacle: null }, 60, "the copy never became ready");
        Assert.True(Get<SecondSite>(a).Status!.Witness);
        Assert.Equal("server B", Get<SecondSite>(a).Status!.Waiting);
        Assert.False(b.IsCompleted);
        await Get<UpkeepState>(a).RefreshAsync();
        Assert.Equal([CheckState.Ok, CheckState.Ok], Get<UpkeepState>(a).Checks.Where(c => c.Title is "Druga lokacija" or "Treći glas").Select(c => c.State));

        Get<IAuditLog>(a).Audit("proba", "poslednji zapis pre predaje");
        var watch = Stopwatch.StartNew();
        Get<ControlLease>(a).HandTo = "Novi Sad";
        a.Dispose();
        var next = await b.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(watch.Elapsed.TotalSeconds < 30, $"took {watch.Elapsed}");
        Assert.Equal(2, Get<ControlLease>(next).Epoch);
        Assert.Null(Get<UpkeepState>(next).Restored);
        await using (var db = Open(_sites.Copy)) Assert.True(await db.Events.AnyAsync(e => e.Text.Contains("poslednji zapis pre predaje")));

        // The old server comes back and finds that its database has been left behind.
        var lease = new ControlLease(_sites.Main, "server A", "Beograd", TimeSpan.FromSeconds(Right));
        var site = new SecondSite(new(_sites.Copy, ConnectionTo("glas"), "SVE"), lease, _sites.Main);
        var standby = new Standby(lease, new(true, true, Key, lease.Duration), "", NullLogger.Instance, site);
        using var stop = new CancellationTokenSource();
        var waiting = standby.WaitForControlAsync(null, stop.Token);
        await Task.Delay(TimeSpan.FromSeconds(Right * 2));
        Assert.False(waiting.IsCompleted);
        Assert.Contains("nije moguće", standby.Approve(Key, "Marko"));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        var (own, peer) = (await site.ReadOwnAsync(default), await site.TryReadPeerAsync(false, default));
        Assert.True(peer!.Timeline > own.Timeline);
        Assert.Contains("ostala iza", site.Rules(true).Main(own, peer, true, null).Text);
    }

    [TwoSitesFact]
    public async Task Lost_location_is_replaced_by_the_copy_and_the_network_must_be_checked_first()
    {
        _sites = new();
        var a = StartAt(copy: false, witness: true);
        var b = Task.Run(() => StartAt(copy: true, witness: true));
        await UntilAsync(() => Get<SecondSite>(a).Status is { Obstacle: null }, 60, "the copy never became ready");
        string before;
        await using (var db = Open(_sites.Main)) before = (await db.Settings.FindAsync(SettingRow.Instance))?.Value ?? "";

        var watch = Stopwatch.StartNew();
        _sites.Lose(copy: false);
        var next = await b.WaitAsync(TimeSpan.FromSeconds(90));
        Assert.InRange(watch.Elapsed.TotalSeconds, Right, 60);
        output.WriteLine($"Taken over {watch.Elapsed.TotalSeconds:0.0} s after the loss");
        a.Dispose();

        var note = Get<UpkeepState>(next).Restored;
        Assert.Equal("Beograd", note?.LostLocation);
        Assert.InRange(note!.TakenAt, DateTime.UtcNow.AddMinutes(-3), DateTime.UtcNow);
        await using (var db = Open(_sites.Copy)) Assert.NotEqual(before, (await db.Settings.FindAsync(SettingRow.Instance))!.Value);

        // The lost location returns with its old database, while the new one works.
        _sites.Return(copy: false);
        await Task.Delay(TimeSpan.FromSeconds(Right));
        Assert.Equal((true, false), (Get<SecondSite>(next).Status!.Reachable, Get<SecondSite>(next).Status!.Replica));
        Assert.True(Get<SecondSite>(next).Confirmed);
    }

    [TwoSitesFact]
    public async Task Without_the_third_place_the_duty_officer_approves_the_takeover()
    {
        _sites = new();
        var a = StartAt(copy: false, witness: false);
        var lease = new ControlLease(_sites.Copy, "server B", "Novi Sad", TimeSpan.FromSeconds(Right));
        var site = new SecondSite(new(_sites.Main, null, "SVE"), lease, _sites.Copy);
        var standby = new Standby(lease, new(true, true, Key, lease.Duration), "", NullLogger.Instance, site);
        var waiting = standby.WaitForControlAsync(null, new CancellationTokenSource(TimeSpan.FromMinutes(3)).Token);
        await UntilAsync(() => Get<SecondSite>(a).Status is { Obstacle: null }, 60, "the copy never became ready");
        Assert.Contains("nije moguće", standby.Approve(Key, "Marko"));

        var watch = Stopwatch.StartNew();
        _sites.Lose(copy: false);
        await UntilAsync(() => standby.Approve(Key, "Marko").Contains("odobreno"), 60, "nobody was asked to approve");
        Assert.True(watch.Elapsed.TotalSeconds > Right * 4, $"asked after {watch.Elapsed}");
        await waiting.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal((2L, "Marko"), (lease.Epoch, standby.ApprovedBy));
        a.Dispose();

        async Task<RestoreNote> NoteAsync()
        {
            await using var db = Open(_sites.Copy);
            return System.Text.Json.JsonSerializer.Deserialize<RestoreNote>((await db.Settings.FindAsync(SettingRow.Restored))!.Value)!;
        }
        Assert.Equal("Beograd", (await NoteAsync()).LostLocation);
        // A second interruption before anybody has checked the network must not hide the first one.
        await site.MarkTakeoverAsync((await lease.ReadAsync(default))!, default);
        Assert.Equal("Beograd", (await NoteAsync()).LostLocation);
        await using (var db = Open(_sites.Copy)) await db.Settings.Where(s => s.Key == SettingRow.Restored).ExecuteDeleteAsync();
        await site.MarkTakeoverAsync((await lease.ReadAsync(default))!, default);
        Assert.StartsWith("Rad je nastavljen na ovoj lokaciji", (await NoteAsync()).Cause);
    }

    [PostgresFact]
    public async Task Location_cut_off_from_both_the_copy_and_the_third_place_sends_no_command()
    {
        Start("proba").Dispose();
        var connection = ConnectionTo("proba");
        var lease = new ControlLease(connection, "server A", "Beograd", TimeSpan.FromSeconds(4));
        Assert.True(await lease.TryTakeAsync(default));
        var site = new SecondSite(new(Nowhere, ConnectionTo("glas"), "SVE"), lease, connection);

        // A busy server may not answer within the 3 s that this look may take. Until the first answer nothing can run out.
        async Task AnsweredAsync()
        {
            for (var i = 0; i < 20; i++)
            {
                Assert.True(await lease.RenewAsync(default));
                Assert.Null(await site.WatchAsync(default));
                // An answer counts from the moment it was asked for, so a slow one may already have run out.
                if (site.Status!.Witness == true && site.Confirmed) return;
            }
            Assert.Fail("the third place never answered in time");
        }
        await AnsweredAsync();
        Assert.True(site.Confirmed);

        var model = SampleGrid.Create();
        var world = new GridWorld(new GridEngine(model, new DateTime(2026, 1, 15, 18, 0, 0), warmUp: false), model, null);
        var store = new GridStore(new Factory(() => OpenDatabase("proba")), NullLogger<GridStore>.Instance, lease);
        PendingCommand Command(int id) => new(id, model.SwitchById("Z13/Z16").Index, false, GridStore.Now, "ana", 0, 0);
        Assert.True(await lease.RenewAsync(default));
        await store.RecordCommandAsync(world, Command(1), default);

        // No more answers from outside. The database here still works and the right in it is still renewed.
        await UntilAsync(() => !site.Confirmed, 10, "still confirmed");
        Assert.True(await lease.RenewAsync(default));
        await Assert.ThrowsAsync<LeaseLostException>(() => store.RecordCommandAsync(world, Command(2), default));
        await store.SaveAsync(world.Engine.PrepareSave(), default);

        await AnsweredAsync();
        Assert.True(await lease.RenewAsync(default));
        await store.RecordCommandAsync(world, Command(3), default);

        // The other location has got the vote meanwhile.
        var other = new SecondSite(new(Nowhere, ConnectionTo("glas"), "SVE"), new ControlLease(connection, "server B", "Novi Sad", TimeSpan.FromSeconds(4)), connection);
        Assert.False(await other.TryTakeVoteAsync(true, default));
        await Task.Delay(TimeSpan.FromSeconds(4.5));
        Assert.True(await other.TryTakeVoteAsync(true, default));
        Assert.True(await lease.RenewAsync(default));
        Assert.NotNull(await site.WatchAsync(default));
        // Not even after that vote has run out.
        await Task.Delay(TimeSpan.FromSeconds(4.5));
        Assert.True(await lease.RenewAsync(default));
        Assert.NotNull(await site.WatchAsync(default));
    }

    private sealed class Factory(Func<DmsDb> open) : IDbContextFactory<DmsDb>
    {
        public DmsDb CreateDbContext() => open();
    }
}

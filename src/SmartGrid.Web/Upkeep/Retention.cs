using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Upkeep;

public enum KeptData { Calls, MeterEvents, Photos, Training }

/// <param name="Days">Null: kept for ever.</param>
public sealed record KeepRule(KeptData Data, int? Days);

/// <summary>
/// Deletes data about people once the agreed time has passed. How long that is, the utility decides: until somebody
/// enters it, nothing is deleted. Outages, orders and the journal are never touched, because reports rest on them.
/// </summary>
public sealed class Retention(IDbContextFactory<DmsDb> factory, GridHost host, WorkFeed feed, TimeProvider clock)
{
    public const int MinDays = 30, MaxDays = 3650;
    public const string Source = "Čuvanje podataka";
    private const int Batch = 2000;
    private const string RanOn = "Keep.RanOn";
    private readonly SemaphoreSlim _daily = new(1, 1);

    private static string Key(KeptData data) => "Keep." + data;

    public static string Name(KeptData data) => data switch
    {
        KeptData.Calls => L("Lični podaci iz prijava"),
        KeptData.MeterEvents => L("Događaji brojila"),
        KeptData.Training => L("Rezultati vežbi"),
        _ => L("Slike uz naloge"),
    };

    public static string Explain(KeptData data) => data switch
    {
        KeptData.Calls => L("Broje se dani od zatvaranja prijave. Brišu se ime, telefon, adresa, napomena i merno mesto, a sama prijava ostaje zbog izveštaja."),
        KeptData.MeterEvents => L("Broje se dani od prijema događaja. Trenutno stanje brojila ostaje."),
        KeptData.Training => L("Broje se dani od kraja vežbe. Briše se ceo rezultat, sa imenom polaznika, potezima i ocenom. Pripremljene vežbe ostaju."),
        _ => L("Broje se dani od završetka ili otkazivanja naloga. Nalog ostaje."),
    };

    public async Task<IReadOnlyList<KeepRule>> RulesAsync(CancellationToken cancel = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancel);
        var saved = await db.Settings.AsNoTracking().Where(s => s.Key.StartsWith("Keep.")).ToDictionaryAsync(s => s.Key, s => s.Value, cancel);
        return [.. Enum.GetValues<KeptData>().Select(d => new KeepRule(d, saved.TryGetValue(Key(d), out var days) ? int.Parse(days, CultureInfo.InvariantCulture) : null))];
    }

    /// <summary>How many records this rule would delete now.</summary>
    public async Task<int> CountAsync(KeptData data, int days, CancellationToken cancel = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancel);
        return data switch
        {
            KeptData.Calls => await Calls(db, Limit(days)).CountAsync(cancel),
            KeptData.MeterEvents => await MeterEvents(db, days).CountAsync(cancel),
            KeptData.Training => await Exercises(db, days).CountAsync(cancel),
            _ => await Photos(db, Limit(days)).CountAsync(cancel),
        };
    }

    /// <summary>Only from the page of an administrator, who was told what will be deleted.</summary>
    internal async Task SetAsync(KeptData data, int? days)
    {
        if (days is < MinDays or > MaxDays) throw new ArgumentOutOfRangeException(nameof(days));
        await using var db = await factory.CreateDbContextAsync();
        var row = await db.Settings.FindAsync(Key(data));
        if (days is null)
        {
            if (row is not null) db.Settings.Remove(row);
        }
        else
        {
            if (row is null) db.Settings.Add(row = new() { Key = Key(data) });
            row.Value = days.Value.ToString(CultureInfo.InvariantCulture);
        }
        await db.SaveChangesAsync();
    }

    /// <summary>Once a day, also when the server was off at the usual time.</summary>
    public async Task RunDailyAsync(CancellationToken cancel)
    {
        await _daily.WaitAsync(cancel);
        try { await RunOnceAsync(cancel); }
        finally { _daily.Release(); }
    }

    private async Task RunOnceAsync(CancellationToken cancel)
    {
        var today = clock.GetLocalNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await using var db = await factory.CreateDbContextAsync(cancel);
        var row = await db.Settings.FindAsync([RanOn], cancel);
        if (row?.Value == today) return;
        await RunAsync(cancel);
        if (row is null) db.Settings.Add(row = new() { Key = RanOn });
        row.Value = today;
        await db.SaveChangesAsync(cancel);
    }

    /// <returns>Records deleted or emptied.</returns>
    public async Task<int> RunAsync(CancellationToken cancel = default)
    {
        var total = 0;
        foreach (var (data, rule) in await RulesAsync(cancel))
        {
            if (rule is not { } days) continue;
            await using var db = await factory.CreateDbContextAsync(cancel);
            // Otherwise SQLite would only mark the place as free and leave the text in the file.
            if (!db.Database.IsNpgsql())
            {
                await db.Database.OpenConnectionAsync(cancel);
                await db.Database.ExecuteSqlRawAsync("PRAGMA secure_delete = ON", cancel);
            }
            var limit = Limit(days);
            var count = 0;
            // In pieces, so that nobody waits long for the tables.
            for (int done; ; count += done)
            {
                done = data switch
                {
                    KeptData.Calls => await Calls(db, limit).OrderBy(c => c.Id).Take(Batch).ExecuteUpdateAsync(u => u
                        .SetProperty(c => c.Caller, "").SetProperty(c => c.Phone, "").SetProperty(c => c.Address, "")
                        .SetProperty(c => c.Note, "").SetProperty(c => c.MeteringPoint, ""), cancel),
                    KeptData.MeterEvents => await MeterEvents(db, days).OrderBy(e => e.Id).Take(Batch).ExecuteDeleteAsync(cancel),
                    KeptData.Training => await Exercises(db, days).OrderBy(r => r.Id).Take(50).ExecuteDeleteAsync(cancel),
                    _ => await Photos(db, limit).OrderBy(p => p.Id).Take(50).ExecuteDeleteAsync(cancel),
                };
                if (done == 0) break;
            }
            if (count == 0) continue;
            total += count;
            host.Audit(Source, data switch
            {
                KeptData.Calls => L($"Obrisani lični podaci iz prijava: {count:N0}, rok {days} dana"),
                KeptData.MeterEvents => L($"Obrisani događaji brojila: {count:N0}, rok {days} dana"),
                KeptData.Training => L($"Obrisani rezultati vežbi: {count:N0}, rok {days} dana"),
                _ => L($"Obrisane slike uz naloge: {count:N0}, rok {days} dana"),
            });
        }
        if (total > 0) feed.Notify();
        return total;
    }

    /// <summary>In grid time, which a simulation may have moved far ahead. Nothing is deleted before the time has really passed.</summary>
    private DateTime Limit(int days)
    {
        var (real, grid) = (DateTime.SpecifyKind(clock.GetLocalNow().DateTime, DateTimeKind.Unspecified), host.Current.Snapshot.Time);
        return (grid < real ? grid : real).AddDays(-days);
    }

    private static IQueryable<CallRow> Calls(DmsDb db, DateTime limit) => db.Calls.Where(c => c.ClosedAt != null && c.ClosedAt < limit
        && (c.Caller != "" || c.Phone != "" || c.Address != "" || c.Note != "" || c.MeteringPoint != ""));

    private IQueryable<MeterEventRow> MeterEvents(DmsDb db, int days)
    {
        var limit = clock.GetUtcNow().UtcDateTime.AddDays(-days);
        return db.MeterEvents.Where(e => e.ReceivedAt < limit);
    }

    private IQueryable<TrainingRunRow> Exercises(DmsDb db, int days)
    {
        var limit = clock.GetUtcNow().UtcDateTime.AddDays(-days);
        return db.TrainingRuns.Where(r => r.EndedAt != null && r.EndedAt < limit);
    }

    private static IQueryable<OrderPhotoRow> Photos(DmsDb db, DateTime limit) => db.OrderPhotos.Where(p => db.Orders.Any(o => o.Id == p.OrderId
        && (o.Status == OrderStatus.Done || o.Status == OrderStatus.Cancelled) && o.FinishedAt != null && o.FinishedAt < limit));
}

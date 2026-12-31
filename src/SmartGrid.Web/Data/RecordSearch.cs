using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public enum RecordKind { Order, Outage, Call, Handover }

/// <summary>Something that people have written once and somebody may look for later.</summary>
/// <param name="Text">Their own words, shown in the answer.</param>
/// <param name="Element">Of the network, empty when it is not about one.</param>
public sealed record WrittenRecord(RecordKind Kind, int Id, DateTime At, string Title, string Text, string Element, string Feeder, string Href);

/// <param name="Whole">Everything that was asked for is in it.</param>
public sealed record FoundRecord(WrittenRecord Record, IReadOnlyList<TextPiece> Snippet, bool Whole);

/// <param name="Latest">When something was done the last time, among those that have everything that was asked for.</param>
/// <param name="Period">The time that the question speaks of, empty when it does not.</param>
/// <param name="Compared">How many records were looked through.</param>
public sealed record SearchAnswer(string Query, IReadOnlyList<FoundRecord> Found, WrittenRecord? Latest, string Period, int Compared);

/// <summary>All that is written, ready to be searched. Read again only after something has changed.</summary>
public sealed class RecordIndex
{
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(10), AtLeast = TimeSpan.FromSeconds(30);
    private sealed record Entry(GridEngine Engine, long Version, DateTime Read, IReadOnlyList<WrittenRecord> Records, TextSearch Search);
    private Entry? _last;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<(IReadOnlyList<WrittenRecord> Records, TextSearch Search)> OfAsync(GridEngine engine, long version, Func<Task<IReadOnlyList<WrittenRecord>>> read)
    {
        await _gate.WaitAsync();
        try
        {
            var age = DateTime.UtcNow - (_last?.Read ?? default);
            if (_last is not { } e || e.Engine != engine || age > (e.Version == version ? Fresh : AtLeast))
            {
                var records = await read();
                _last = e = new(engine, version, DateTime.UtcNow, records, await Task.Run(() => new TextSearch([.. records.Select(r => $"{r.Title} {r.Text} {r.Element} {r.Feeder}")])));
            }
            return (e.Records, e.Search);
        }
        finally { _gate.Release(); }
    }
}

/// <summary>
/// "When did we last replace a joint on Z3?" Looks through finished and open orders, outages, calls and notes of the shifts. Which record
/// was the right one is said by the person who looked for it, and that is kept as an example.
/// </summary>
public sealed class RecordSearch(AccessGuard guard, GridEngine engine, WorkFeed feed, RecordIndex index, IDbContextFactory<DmsDb> factory)
{
    public const int Shown = 20;
    /// <summary>Of one kind, the newest first. Older ones are not searched.</summary>
    public const int MostRead = 20_000;
    private static readonly string[] LastTime = ["zadnj", "poslednj", "last "];
    private static readonly string[] Past = ["today", "yesterday", "week", "month", "year", "last_month", "last_year"];

    /// <returns>Null without the right to look, or without a question.</returns>
    public async Task<SearchAnswer?> FindAsync(string query, int most = Shown)
    {
        if (await guard.RequireAsync(Roles.All) is not { } user) return null;
        query = OutageDesk.Clip(query, 300);
        if (query == "") return null;
        // What customers and shifts have said is only for those who work with them.
        var operates = Roles.Operators.Contains(user.Role);
        var (records, search) = await index.OfAsync(engine, feed.Version, ReadAsync);
        var when = LanguageRules.Ask(query, _ => false).When;
        var (from, to, period) = Past.Contains(when) ? LanguageTasks.Period(when, engine.Snapshot.Time, "today") : (DateTime.MinValue, DateTime.MaxValue, "");
        bool Wanted(int doc) => (operates || records[doc].Kind is RecordKind.Order or RecordKind.Outage) && (period == "" || records[doc].At >= from && records[doc].At <= to);
        var asked = period == "" ? query : LanguageRules.WithoutTime(query);
        var hits = search.Find(asked, 200, Wanted);
        // Who asks for the last time wants the newest first, as long as it has everything.
        if (LastTime.Any(w => LanguageTasks.Plain(query).Contains(w, StringComparison.Ordinal))) hits = [.. hits.OrderByDescending(h => h.Share >= 0.99).ThenByDescending(h => h.Share >= 0.99 ? records[h.Doc].At : default)];
        var whole = hits.Where(h => h.Share >= 0.99).ToList();
        return new(query, [.. hits.Take(most).Select(h => new FoundRecord(records[h.Doc], TextSearch.Snippet(records[h.Doc].Text, asked), h.Share >= 0.99))],
            whole.Count == 0 ? null : whole.Select(h => records[h.Doc]).MaxBy(r => r.At), period, Enumerable.Range(0, records.Count).Count(i => operates || records[i].Kind is RecordKind.Order or RecordKind.Outage));
    }

    /// <summary>The person says which record was looked for, or that none of them was.</summary>
    public async Task<bool> JudgeAsync(SearchAnswer answer, WrittenRecord? right)
    {
        if (await guard.RequireAsync(Roles.All) is not { } user) return false;
        var rank = right is null ? 0 : answer.Found.ToList().FindIndex(f => f.Record == right) + 1;
        if (right is not null && rank == 0) return false;
        await using var db = await factory.CreateDbContextAsync();
        db.Proposals.Add(Proposals.Kept(engine, user.UserName!, "search", $"search:{answer.Query}", answer.Query, right is null ? "" : $"{right.Title}\n{right.Text}",
            new { rank, right = right is null ? "" : Name(right), offered = answer.Found.Select(f => Name(f.Record)) }, rank == 1, otherwise: right is null ? "none" : "changed"));
        await db.SaveChangesAsync();
        return true;
    }

    private static string Name(WrittenRecord r) => $"{r.Kind.ToString().ToLowerInvariant()}:{r.Id}";

    public static string KindText(RecordKind kind) => kind switch { RecordKind.Order => L("Nalog"), RecordKind.Outage => L("Prekid"), RecordKind.Call => L("Prijava"), _ => L("Smena") };

    private async Task<IReadOnlyList<WrittenRecord>> ReadAsync()
    {
        var (scope, model) = (engine.Scope, engine.Model);
        var normal = Topology.Trace(model, model.NormalState());
        var places = new Dictionary<string, (string Name, string Feeder)>(StringComparer.OrdinalIgnoreCase);
        (string Name, string Feeder) Place(string id)
        {
            if (id == "") return ("", "");
            if (places.TryGetValue(id, out var known)) return known;
            if (GridElement.Find(model, id) is not { } e) return places[id] = ("", "");
            var bus = e.Kind switch { ElementKind.Station => e.Index, ElementKind.Section => model.Branches[e.Index].From, _ => model.Switches[e.Index].Bus };
            return places[id] = (e.Name, normal.NodeFeeder[bus] is >= 0 and var f ? model.Feeders[f].Id : "");
        }

        await using var db = await factory.CreateDbContextAsync();
        List<WrittenRecord> all = [];
        var orders = await db.Orders.AsNoTracking().Where(o => o.Scope == scope).OrderByDescending(o => o.Id).Take(MostRead)
            .Select(o => new { o.Id, o.Title, o.Description, o.Result, o.Element, At = o.FinishedAt ?? o.CreatedAt, Crew = o.Crew == null ? "" : o.Crew.Name, Materials = o.Materials.Select(m => m.Name).ToList() }).ToListAsync();
        foreach (var o in orders)
        {
            var (name, feeder) = Place(o.Element);
            all.Add(new(RecordKind.Order, o.Id, o.At, L($"Nalog {o.Id}: {o.Title}"), Join(o.Result, o.Description, string.Join(", ", o.Materials), o.Crew), Join(o.Element, name), feeder, $"/nalozi/{o.Id}"));
        }
        var outages = await db.Outages.AsNoTracking().Where(o => o.Scope == scope).OrderByDescending(o => o.Id).Take(MostRead)
            .Select(o => new { o.Id, o.StartedAt, o.Device, o.Feeder, o.Section, o.Cause, o.Note }).ToListAsync();
        foreach (var o in outages)
            all.Add(new(RecordKind.Outage, o.Id, o.StartedAt, L($"Prekid {o.Id}, {(o.Feeder == "" ? o.Device : o.Feeder)}"), Join(o.Note, o.Cause == OutageCause.Unknown ? "" : L($"Uzrok: {o.Cause.Text().ToLowerInvariant()}")),
                Join(o.Section ?? "", o.Device), o.Feeder, $"/prekidi/{o.Id}"));
        var calls = await db.Calls.AsNoTracking().Where(c => c.Scope == scope && c.Note != "").OrderByDescending(c => c.Id).Take(MostRead)
            .Select(c => new { c.Id, c.ReceivedAt, c.Station, c.Address, c.Note, c.Resolution, c.OrderId, c.OutageId }).ToListAsync();
        foreach (var c in calls)
        {
            var (name, feeder) = Place(c.Station);
            all.Add(new(RecordKind.Call, c.Id, c.ReceivedAt, L($"Prijava {c.Id}, {(name == "" ? c.Station : name)}"), Join(c.Note, c.Address, c.Resolution), c.Station, feeder,
                c.OrderId is { } order ? $"/nalozi/{order}" : c.OutageId is { } outage ? $"/prekidi/{outage}" : "/prijave"));
        }
        foreach (var h in await db.Handovers.AsNoTracking().Where(h => h.Scope == scope && h.Note != "").OrderByDescending(h => h.Id).Take(MostRead).Select(h => new { h.Id, h.WrittenAt, h.FromUser, h.Note }).ToListAsync())
            all.Add(new(RecordKind.Handover, h.Id, h.WrittenAt, L($"Predaja smene, {h.FromUser}"), h.Note, "", "", "/smena"));
        return all;
    }

    private static string Join(params string[] parts) => string.Join(". ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim().TrimEnd('.')));
}

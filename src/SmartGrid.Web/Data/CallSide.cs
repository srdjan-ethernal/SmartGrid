using Microsoft.EntityFrameworkCore;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <param name="Silent">The meter has been without supply for longer than a few days, which is no fault of today.</param>
public sealed record CallSide(SideFacts Facts, DateTime? Silent, bool Medical)
{
    public string Verdict => Facts.Side == FaultSide.Network ? L("Kvar je verovatno u mreži. Pošalji ekipu.")
        : Medical ? L("Kvar je verovatno kod potrošača, ali neko zavisi od medicinskog uređaja. Pošalji ekipu odmah.")
        : L("Kvar je verovatno kod potrošača. Zamoli ga da proveri glavni osigurač i zaštitnu sklopku pre nego što pošalješ ekipu. Ako ni posle toga nema struje, pošalji je.");

    public IReadOnlyList<string> Why
    {
        get
        {
            List<string> why = [];
            if (Facts.MeterDark == true) why.Add(L("Njegovo brojilo javlja da nema napona."));
            if (Facts.MeterDark == false) why.Add(L("Njegovo brojilo javlja nestanak napona, a sada ga nije javilo."));
            if (Silent is { } since) why.Add(L($"Njegovo brojilo je bez napona još od {ShowDay(since)}. Proveri da li je merno mesto isključeno."));
            if (Facts.Neighbours > 0) why.Add(L($"Iz istog mesta je u poslednjih {CallSides.Hours} sati zvalo još potrošača: {Facts.Neighbours}."));
            if (Facts.DarkMeters >= SideFacts.LeastDark) why.Add(L($"Bez napona je još brojila na istom mestu: {Facts.DarkMeters}."));
            if (Facts.Alike >= SideFacts.LeastAlike) why.Add(L($"Ranijih ovakvih prijava kod kojih piše šta je bilo: {Facts.Alike}. Kod potrošača je bilo: {Facts.AtCustomer}."));
            return why;
        }
    }
}

/// <summary>Says whether a single call is worth a drive, before a crew is sent.</summary>
public static class CallSides
{
    public const int Hours = 3;
    private const int Years = 2, MostPast = 2000, FreshDays = 3;

    /// <returns>Null when nothing speaks for one or the other.</returns>
    public static async Task<CallSide?> FindAsync(DmsDb db, CallRow call, bool medical)
    {
        var (scope, now, station, feeder, point, who) = (call.Scope, call.ReceivedAt, call.Station, call.LowFeeder, call.MeteringPoint, ReturningCalls.Who(call.MeteringPoint, call.Phone, call.Address));
        var (lately, fresh) = (now.AddHours(-Hours), now.AddDays(-FreshDays));
        var own = point == "" ? null : await db.MeterStates.AsNoTracking().FirstOrDefaultAsync(m => m.Number == point);
        var others = (await db.Calls.AsNoTracking().Where(c => c.Scope == scope && c.Id != call.Id && c.Station == station && c.Kind == CallKind.NoSupply && c.ClosedAt == null && c.ReceivedAt >= lately && c.ReceivedAt <= now)
            .Select(c => new { c.Id, c.LowFeeder, c.MeteringPoint, c.Phone, c.Address }).ToListAsync())
            .Where(c => feeder == "" || c.LowFeeder == "" || c.LowFeeder == feeder).Select(c => ReturningCalls.Who(c.MeteringPoint, c.Phone, c.Address) is { Length: > 0 } other ? other : $"#{c.Id}").Where(o => o != who).Distinct().Count();
        var dark = await db.MeterStates.AsNoTracking().Where(m => m.Dark && m.Station == station && m.Number != point && m.Since >= fresh)
            .Join(db.MeteringPoints, m => m.Number, p => p.Number, (_, p) => p.LowFeeder).CountAsync(f => feeder == "" || f == "" || f == feeder);

        var since = now.AddYears(-Years);
        var past = await db.Calls.AsNoTracking().Where(c => c.Scope == scope && c.Id != call.Id && c.Kind == CallKind.NoSupply && c.OutageId == null && c.ClosedAt != null && c.ReceivedAt >= since)
            .OrderByDescending(c => c.Id).Take(MostPast).Select(c => new { c.Resolution, c.OrderId }).ToListAsync();
        var numbers = past.Where(c => c.OrderId is not null).Select(c => c.OrderId!.Value).Distinct().ToList();
        Dictionary<int, string> results = [];
        foreach (var some in numbers.Chunk(500))
            foreach (var o in await db.Orders.AsNoTracking().Where(o => some.Contains(o.Id) && o.Result != "").Select(o => new { o.Id, o.Result }).ToListAsync()) results[o.Id] = o.Result;
        // The crew that was there knows it better than whoever closed the call.
        var sides = past.Select(c => c.OrderId is { } order && results.TryGetValue(order, out var result) && FaultSides.Of(result) is var read and not FaultSide.Unsure ? read : FaultSides.Of(c.Resolution)).Where(s => s != FaultSide.Unsure).ToList();

        var silent = own is { Dark: true } && own.Since < fresh ? own.Since : (DateTime?)null;
        var facts = new SideFacts(own is null || silent is not null ? null : own.Dark, others, dark, sides.Count, sides.Count(s => s == FaultSide.Customer));
        return facts.Side == FaultSide.Unsure ? null : new(facts, silent, medical);
    }
}

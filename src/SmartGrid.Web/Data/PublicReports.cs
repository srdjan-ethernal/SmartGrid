using System.Collections.Concurrent;
using System.Net;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>What a customer fills in on the public page.</summary>
public sealed class PublicReportInput
{
    public string MeteringPoint { get; set; } = "";
    public CallKind Kind { get; set; } = CallKind.NoSupply;
    public string Name { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Note { get; set; } = "";
    /// <summary>Hidden from people. Only a program fills it in.</summary>
    public string Website { get; set; } = "";
}

/// <summary>How many reports one address and everybody together may send, so that nobody can flood the dispatcher.</summary>
public sealed class PublicReportLimits(TimeProvider clock)
{
    public const int PerAddress = 5;
    public const int Everybody = 300;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _byAddress = new();
    private readonly Queue<DateTime> _all = new();
    private readonly Lock _lock = new();

    /// <summary>Counts the attempt when it is allowed.</summary>
    public bool TryTake(IPAddress? address)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var key = address?.ToString() ?? "";
        lock (_lock)
        {
            static void Drop(Queue<DateTime> q, DateTime from) { while (q.Count > 0 && q.Peek() < from) q.Dequeue(); }
            var mine = _byAddress.GetOrAdd(key, _ => new());
            Drop(mine, now - Window);
            Drop(_all, now - Window);
            if (mine.Count >= PerAddress || _all.Count >= Everybody) return false;
            mine.Enqueue(now);
            _all.Enqueue(now);
            // Addresses that went quiet are forgotten.
            if (_byAddress.Count > 10_000)
                foreach (var (k, q) in _byAddress)
                    if (q.Count == 0 || q.Peek() < now - Window) _byAddress.TryRemove(k, out _);
            return true;
        }
    }
}

/// <summary>Calls from the public page. Only metering points from the billing list are taken, so that nobody can report a made-up place.</summary>
public sealed class PublicReports(OutageDesk desk, GridEngine engine, PublicReportLimits limits, IDbContextFactory<DmsDb> factory)
{
    public const string Source = "javna strana";
    public static readonly TimeSpan Repeat = TimeSpan.FromMinutes(30);

    public static (CallKind Kind, string Text)[] Kinds => 
    [
        (CallKind.NoSupply, L("Nemam struju")),
        (CallKind.BadVoltage, L("Struja treperi ili je slaba")),
        (CallKind.Danger, L("Opasnost: pala žica, varničenje, otvoren ormar")),
    ];

    /// <param name="Ok">False when the report was not taken; the text then says why.</param>
    public sealed record Answer(bool Ok, string Text, bool Danger = false);

    public async Task<Answer> SendAsync(PublicReportInput input, IPAddress? address)
    {
        // A program that fills in the hidden field is told that all went well and nothing is recorded.
        if (input.Website.Trim() != "") return new(true, L("Prijava je primljena."));
        if (!Kinds.Any(k => k.Kind == input.Kind)) return new(false, L("Izaberite šta se desilo."));
        var number = OutageDesk.Clip(input.MeteringPoint, 40);
        if (number == "") return new(false, L("Upišite broj mernog mesta sa računa za struju."));
        if (input.Phone.Trim() is { Length: > 0 } phone && (phone.Length > 30 || phone.Any(c => !char.IsDigit(c) && c is not (' ' or '+' or '-' or '/' or '(' or ')'))))
            return new(false, L("Broj telefona nije ispravan."));
        if (!limits.TryTake(address)) return new(false, L("Previše prijava u kratkom vremenu. Pokušajte ponovo za nekoliko minuta ili pozovite dežurnu službu."));
        var place = await desk.PlaceAsync(number, "");
        if (!place.Known) return new(false, L("Taj broj mernog mesta nije poznat. Proverite ga na računu za struju ili pozovite dežurnu službu."));

        await using (var db = await factory.CreateDbContextAsync())
        {
            var since = engine.Snapshot.Time - Repeat;
            if (input.Kind != CallKind.Danger && await db.Calls.AnyAsync(c => c.Scope == engine.Scope && c.MeteringPoint == place.MeteringPoint && c.Kind == input.Kind
                    && c.ClosedAt == null && c.ReceivedAt >= since))
                return new(true, L("Vašu prijavu već imamo i dežurna služba radi na njoj. Ne morate je slati ponovo."));
        }
        var recorded = await desk.RecordCallAsync(Source, new()
        {
            Kind = input.Kind, MeteringPoint = place.MeteringPoint, Caller = input.Name, Phone = input.Phone,
            Note = OutageDesk.Clip(L("Sa javne strane. ") + input.Note, 500),
        });
        if (!recorded.Ok || recorded.Call is not { } call) return new(false, L("Prijava trenutno ne može da se primi. Pozovite dežurnu službu."));
        if (call.Kind == CallKind.Danger)
            return new(true, L("Prijava je primljena. Udaljite se i ništa ne dirajte. Ako je neko u opasnosti, odmah pozovite dežurnu službu ili hitne službe telefonom."), true);
        if (call.Kind != CallKind.NoSupply) return new(true, L("Prijava je primljena. Dežurna služba će je proveriti."));
        return new(true, await StateAsync(call));
    }

    /// <summary>What the customer may know: whether the outage is known and when supply returns. Nothing about the network.</summary>
    private async Task<string> StateAsync(CallRow call)
    {
        if (call.OutageId is { } id)
        {
            await using var db = await factory.CreateDbContextAsync();
            var outage = await db.Outages.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id);
            var back = outage?.EstimatedAt is { } at ? L($" Očekivani povratak napajanja: {Labels.Time(at)}.") : L(" Vreme povratka još nije procenjeno.");
            return L("Prijava je primljena. Prekid na vašem mestu je poznat i ekipa radi na njemu.") + back;
        }
        var bus = engine.Model.Buses.FirstOrDefault(b => b.Id == call.Station);
        if (bus is not null && !engine.Snapshot.Topology.IsLive(bus.Index))
            return L("Prijava je primljena. Vaše mesto je bez napajanja i prekid se upravo beleži.");
        return L("Prijava je primljena. Mreža do vaše trafostanice radi, pa kvar može biti u vašoj ulici ili u kućnoj instalaciji. Proverite osigurače u razvodnom ormanu. Ako su ispravni, dežurna ekipa će proveriti.");
    }
}

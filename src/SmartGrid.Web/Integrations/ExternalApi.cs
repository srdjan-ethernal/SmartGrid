using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Integrations;

// The interface for other systems of the utility. Names are in Serbian, because the people who connect those systems read them.
#pragma warning disable IDE1006

/// <param name="MapaX">Place of the connection on the map, in the units of the network, optional.</param>
/// <param name="Faza">L1, L2, L3 or 3F, optional.</param>
public sealed record MernoMesto(string? Broj, string? Stanica, string? Izvod = null, double? MapaX = null, double? MapaY = null, string? Faza = null);
public sealed record DogadjajBrojila(string? Broj, string? Dogadjaj, DateTimeOffset Vreme);
/// <param name="Kwh">Stanje registra potrošnje (ukupno, ne za period).</param>
public sealed record OcitavanjeBrojila(string? Broj, DateTimeOffset Vreme, double? Kwh);
public sealed record Prijava(string? Vrsta, string? MernoMesto, string? Stanica, string? Ime, string? Telefon, string? Adresa, string? Napomena);
/// <param name="Od">Početak perioda; najviše jedan dan.</param>
/// <param name="VetarKmh">Najjači udari vetra.</param>
/// <param name="LedMm">Led na provodnicima, debljina.</param>
/// <param name="SnegCm">Mokar sneg.</param>
public sealed record PrognozaVremena(DateTimeOffset Od, DateTimeOffset Do, double? VetarKmh, double? Temperatura, double? LedMm, double? SnegCm, bool? Grmljavina,
    double? Oblacnost = null);
public sealed record Greska(string Poruka);
/// <param name="Oznaka">Oznaka zahteva u EMS-u, jedinstvena za taj sistem.</param>
/// <param name="Od">Početak; bez njega odmah.</param>
/// <param name="SmenaMinuta">Koliko je jedan blok izvoda isključen pre nego što ga zameni sledeći: 30, 60 ili 120.</param>
public sealed record ZahtevRedukcije(string? Oznaka, double? Mw, DateTimeOffset? Od, DateTimeOffset? Do, int? SmenaMinuta);
public sealed record StanjeRedukcije(string Oznaka, string Stanje, double Mw, DateTime Od, DateTime Do, int SmenaMinuta, int? IskljucenBlok, double IskljucenoMw,
    int Blokova, string? Napomena);

#pragma warning restore IDE1006

/// <param name="Count">Records accepted, for the overview of connections.</param>
/// <param name="Error">Why the request was refused, kept so that an administrator can see it.</param>
/// <param name="Changed">Pages are told only after the system's own record is up to date.</param>
public sealed record ApiAnswer(int Status, object Body, int Count = 0, string? Error = null, bool Changed = false)
{
    public static ApiAnswer Ok(object body, int count = 1, bool changed = false) => new(StatusCodes.Status200OK, body, count, Changed: changed);
    public static ApiAnswer Bad(string message) => new(StatusCodes.Status400BadRequest, new Greska(message), Error: message);
}

/// <summary>
/// Other systems call these with their own key in the header. Each key is for one kind of data. When a system is down
/// nothing here waits for it: the pages show the last data and how old it is.
/// </summary>
public static class ExternalApi
{
    public const string KeyHeader = "X-Kljuc";
    public const string Prefix = "/api/v1";
    public const int MaxEvents = 10_000;
    public const int MaxPoints = 2_000_000;

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup(Prefix).AllowAnonymous().DisableAntiforgery().WithMetadata(new SkipStatusCodePagesAttribute());
        api.MapGet("/stanje", (HttpRequest r, ExternalGate gate) => gate.RunAsync(r, null, gate.HelloAsync));
        api.MapPut("/merna-mesta", (HttpRequest r, [FromBody] MernoMesto[] body, ExternalGate gate) =>
            gate.RunAsync(r, SystemKind.Billing, s => gate.ReplacePointsAsync(s, body)));
        api.MapPost("/brojila/dogadjaji", (HttpRequest r, [FromBody] DogadjajBrojila[] body, ExternalGate gate) =>
            gate.RunAsync(r, SystemKind.Meters, s => gate.MeterEventsAsync(s, body)));
        api.MapPost("/brojila/ocitavanja", (HttpRequest r, [FromBody] OcitavanjeBrojila[] body, ExternalGate gate) =>
            gate.RunAsync(r, SystemKind.Meters, s => gate.MeterReadsAsync(s, body)));
        api.MapPost("/prijave", (HttpRequest r, [FromBody] Prijava body, ExternalGate gate) =>
            gate.RunAsync(r, SystemKind.ContactCenter, s => gate.CallAsync(s, body)));
        api.MapPost("/vreme/prognoza", (HttpRequest r, [FromBody] PrognozaVremena[] body, ExternalGate gate) =>
            gate.RunAsync(r, SystemKind.Weather, s => gate.WeatherAsync(s, body)));
        api.MapGet("/napajanje", (HttpRequest r, string? mernoMesto, string? stanica, ExternalGate gate) =>
            gate.RunAsync(r, SystemKind.ContactCenter, _ => gate.SupplyAsync(mernoMesto, stanica)));
        api.MapGet("/prekidi", (HttpRequest r, int? sati, ExternalGate gate) =>
            gate.RunAsync(r, SystemKind.ContactCenter, _ => gate.OutagesAsync(sati ?? 24)));
        api.MapGet("/najave", (HttpRequest r, int? dana, ExternalGate gate) =>
            gate.RunAsync(r, SystemKind.ContactCenter, _ => gate.AnnouncementsAsync(dana ?? 7)));
        api.MapPost("/redukcija", (HttpRequest r, [FromBody] ZahtevRedukcije body, ExternalGate gate) =>
            gate.RunAsync(r, SystemKind.Transmission, s => gate.ShedAsync(s, body)));
        api.MapGet("/redukcija/{oznaka}", (HttpRequest r, string oznaka, ExternalGate gate) =>
            gate.RunAsync(r, SystemKind.Transmission, s => gate.ShedStateAsync(s, oznaka)));
        api.MapDelete("/redukcija/{oznaka}", (HttpRequest r, string oznaka, ExternalGate gate) =>
            gate.RunAsync(r, SystemKind.Transmission, s => gate.CancelShedAsync(s, oznaka)));
    }
}

public sealed class ExternalGate(GridHost host, OutageDesk desk, WorkFeed feed, IDbContextFactory<DmsDb> factory, TimeProvider clock)
{
    private static readonly (string Text, CallKind Kind)[] CallKinds =
        [("bez-napona", CallKind.NoSupply), ("los-napon", CallKind.BadVoltage), ("opasnost", CallKind.Danger), ("drugo", CallKind.Other)];

    /// <summary>Checks the key, does the work and notes how the system is doing.</summary>
    public async Task<IResult> RunAsync(HttpRequest request, SystemKind? kind, Func<ExternalSystemRow, Task<ApiAnswer>> work)
    {
        var key = request.Headers[ExternalApi.KeyHeader].ToString();
        if (key == "") return Results.Json(new Greska(L($"Nedostaje ključ u zaglavlju {ExternalApi.KeyHeader}.")), statusCode: StatusCodes.Status401Unauthorized);
        var hash = Integration.Hash(key);
        ExternalSystemRow? system;
        await using (var db = await factory.CreateDbContextAsync())
            system = await db.ExternalSystems.AsNoTracking().FirstOrDefaultAsync(s => s.KeyHash == hash && s.Active);
        if (system is null) return Results.Json(new Greska(L("Ključ ne važi.")), statusCode: StatusCodes.Status401Unauthorized);
        if (kind is { } wanted && system.Kind != wanted)
            return Results.Json(new Greska(L($"Ključ sistema „{system.Name}“ važi za: {system.Kind.Text()}.")), statusCode: StatusCodes.Status403Forbidden);
        var answer = await work(system);
        var now = clock.GetUtcNow().UtcDateTime;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var rows = db.ExternalSystems.Where(s => s.Id == system.Id);
            if (answer.Error is { } error)
                await rows.ExecuteUpdateAsync(u => u.SetProperty(s => s.LastErrorAt, now).SetProperty(s => s.LastError, OutageDesk.Clip(error, 500)));
            else await rows.ExecuteUpdateAsync(u => u.SetProperty(s => s.LastSeenAt, now).SetProperty(s => s.LastCount, answer.Count));
        }
        if (answer.Changed) feed.Notify();
        return Results.Json(answer.Body, statusCode: answer.Status);
    }

    public Task<ApiAnswer> HelloAsync(ExternalSystemRow system) =>
        Task.FromResult(ApiAnswer.Ok(new { sistem = system.Name, vrsta = system.Kind.Text(), rezim = Mode(), mreza = host.Current.Model.Name }, 0));

    public async Task<ApiAnswer> ReplacePointsAsync(ExternalSystemRow system, MernoMesto[] points)
    {
        if (points.Length > ExternalApi.MaxPoints) return ApiAnswer.Bad(L($"Najviše {ExternalApi.MaxPoints:N0} mernih mesta u jednom pozivu."));
        if (points.Length == 0) return ApiAnswer.Bad(L("Spisak je prazan. Prazan spisak bi obrisao sva merna mesta, pa se ne prihvata."));
        await using var db = await factory.CreateDbContextAsync();
        var result = await Integration.ReplacePointsAsync(db, host.Current.Model, points.Select(p => (p.Broj ?? "", p.Stanica ?? "", p.Izvod ?? "", p.MapaX, p.MapaY, p.Faza ?? "")));
        if (!result.Ok) return ApiAnswer.Bad(result.Message);
        host.Audit(system.Name, L($"Merna mesta iz obračuna: {result.Stored}, bez stanice {result.Skipped}"));
        return ApiAnswer.Ok(new { uvezeno = result.Stored, bezStanice = result.Skipped, nepoznateStanice = result.Unknown, bezIzvoda = result.WithoutFeeder, nepoznatiIzvodi = result.UnknownFeeders }, result.Stored, changed: true);
    }

    public async Task<ApiAnswer> MeterEventsAsync(ExternalSystemRow system, DogadjajBrojila[] events)
    {
        if (events.Length > ExternalApi.MaxEvents) return ApiAnswer.Bad(L($"Najviše {ExternalApi.MaxEvents:N0} događaja u jednom pozivu."));
        var latest = GridStore.Now.AddMinutes(5);
        var parsed = new List<(string Number, MeterSignal Signal, DateTime At)>();
        for (var i = 0; i < events.Length; i++)
        {
            var e = events[i];
            var number = OutageDesk.Clip(e.Broj, 40);
            if (number == "") return ApiAnswer.Bad(L($"Događaj {i + 1}: nedostaje broj mernog mesta."));
            MeterSignal? signal = e.Dogadjaj?.Trim().ToLowerInvariant() switch
            {
                "nestanak" => MeterSignal.PowerOff, "povratak" => MeterSignal.PowerOn, "poklopac" or "magnet" => MeterSignal.Tamper, _ => null,
            };
            if (signal is null) return ApiAnswer.Bad(L($"Događaj {i + 1}: „{e.Dogadjaj}“ nije dozvoljen. Upiši „nestanak“, „povratak“, „poklopac“ ili „magnet“."));
            if (e.Vreme == default) return ApiAnswer.Bad(L($"Događaj {i + 1}: nedostaje vreme."));
            var at = DateTime.SpecifyKind(e.Vreme.ToLocalTime().DateTime, DateTimeKind.Unspecified);
            if (at > latest) return ApiAnswer.Bad(L($"Događaj {i + 1}: vreme {ShowDayTime(at)} je u budućnosti. Proveri sat sistema brojila."));
            parsed.Add((number, signal.Value, at));
        }
        await using var db = await factory.CreateDbContextAsync();
        var numbers = parsed.Select(p => p.Number).Distinct().ToList();
        var points = new Dictionary<string, string>();
        var states = new Dictionary<string, MeterStateRow>();
        foreach (var chunk in numbers.Chunk(1000))
        {
            foreach (var p in await db.MeteringPoints.AsNoTracking().Where(p => chunk.Contains(p.Number)).ToListAsync()) points[p.Number] = p.Station;
            foreach (var s in await db.MeterStates.Where(s => chunk.Contains(s.Number)).ToListAsync()) states[s.Number] = s;
        }
        var (received, accepted, changed) = (DateTime.UtcNow, 0, false);
        var unknown = new SortedSet<string>();
        foreach (var (number, signal, at) in parsed.OrderBy(p => p.At))
        {
            if (!points.TryGetValue(number, out var station))
            {
                unknown.Add(number);
                continue;
            }
            accepted++;
            db.MeterEvents.Add(new() { Number = number, Station = station, Signal = signal, At = at, ReceivedAt = received, SystemId = system.Id });
            // Opening the meter says nothing about the voltage; it counts for the check of unauthorised consumption.
            if (signal == MeterSignal.Tamper) continue;
            var dark = signal == MeterSignal.PowerOff;
            if (!states.TryGetValue(number, out var state))
            {
                states[number] = state = new() { Number = number, Station = station, Dark = dark, Since = at };
                db.MeterStates.Add(state);
                changed |= dark;
            }
            // A late message about something older says nothing about now.
            else if (at >= state.Since)
            {
                changed |= state.Dark != dark;
                (state.Dark, state.Since, state.Station) = (dark, state.Dark == dark ? state.Since : at, station);
            }
        }
        await db.SaveChangesAsync();
        return ApiAnswer.Ok(new { primljeno = accepted, nepoznataMernaMesta = unknown.Count, primeri = unknown.Take(20) }, accepted, changed);
    }

    public async Task<ApiAnswer> MeterReadsAsync(ExternalSystemRow system, OcitavanjeBrojila[] reads)
    {
        if (reads.Length > MeterReadings.MaxReads) return ApiAnswer.Bad(L($"Najviše {MeterReadings.MaxReads:N0} očitavanja u jednom pozivu."));
        var latest = GridStore.Now.AddMinutes(5);
        var parsed = new List<(string Number, DateTime At, double Kwh)>(reads.Length);
        for (var i = 0; i < reads.Length; i++)
        {
            var r = reads[i];
            var number = OutageDesk.Clip(r.Broj, 40);
            if (number == "") return ApiAnswer.Bad(L($"Očitavanje {i + 1}: nedostaje broj mernog mesta."));
            if (r.Vreme == default) return ApiAnswer.Bad(L($"Očitavanje {i + 1}: nedostaje vreme."));
            if (r.Kwh is not { } kwh || !double.IsFinite(kwh) || kwh < 0) return ApiAnswer.Bad(L($"Očitavanje {i + 1}: stanje registra (kwh) nije ispravno."));
            var at = DateTime.SpecifyKind(r.Vreme.ToLocalTime().DateTime, DateTimeKind.Unspecified);
            if (at > latest) return ApiAnswer.Bad(L($"Očitavanje {i + 1}: vreme {ShowDayTime(at)} je u budućnosti. Proveri sat sistema brojila."));
            parsed.Add((number, at, kwh));
        }
        await using var db = await factory.CreateDbContextAsync();
        var result = await MeterReadings.AddAsync(db, parsed);
        return ApiAnswer.Ok(new
        {
            primljeno = result.Accepted, ponovljeno = result.Duplicates, prvoStanje = result.Baselines, sumnjivo = result.Suspect,
            nepoznataMernaMesta = result.UnknownCount, primeri = result.Unknown,
        }, result.Accepted);
    }

    public async Task<ApiAnswer> WeatherAsync(ExternalSystemRow system, PrognozaVremena[] forecast)
    {
        if (forecast.Length is 0 or > 100) return ApiAnswer.Bad(L("Pošalji od 1 do 100 perioda."));
        var windows = new List<WeatherWindow>(forecast.Length);
        for (var i = 0; i < forecast.Length; i++)
        {
            var f = forecast[i];
            if (f.Od == default || f.Do == default) return ApiAnswer.Bad(L($"Period {i + 1}: nedostaje početak ili kraj (od, do)."));
            DateTime Local(DateTimeOffset t) => DateTime.SpecifyKind(t.ToLocalTime().DateTime, DateTimeKind.Unspecified);
            var w = new WeatherWindow(Local(f.Od), Local(f.Do), f.VetarKmh ?? 0, f.Temperatura ?? 15, f.LedMm ?? 0, f.SnegCm ?? 0, f.Grmljavina ?? false, f.Oblacnost);
            if (FaultRisks.Check(w) is { } wrong) return ApiAnswer.Bad(L($"Period {i + 1}: {wrong}."));
            windows.Add(w);
        }
        await using var db = await factory.CreateDbContextAsync();
        await FaultRisks.SaveAsync(db, windows, false, system.Name);
        return ApiAnswer.Ok(new { primljeno = windows.Count }, windows.Count, changed: true);
    }

    public async Task<ApiAnswer> ShedAsync(ExternalSystemRow system, ZahtevRedukcije request)
    {
        var reference = request.Oznaka?.Trim() ?? "";
        if (reference is "" or { Length: > 100 }) return ApiAnswer.Bad(L("Upiši oznaku zahteva (oznaka), najviše 100 znakova."));
        if (request.Mw is not (> 0 and <= 10_000) or null) return ApiAnswer.Bad(L("Snaga (mw) mora biti veća od 0 i najviše 10.000 MW."));
        if (request.SmenaMinuta is { } slot && !LoadShedding.SlotChoices.Contains(slot))
            {
            var choices = string.Join(", ", LoadShedding.SlotChoices);
            return ApiAnswer.Bad(L($"Smena (smenaMinuta) može biti {choices} minuta."));
        }
        static DateTime Local(DateTimeOffset t) => DateTime.SpecifyKind(t.ToLocalTime().DateTime, DateTimeKind.Unspecified);
        var now = DateTime.SpecifyKind(host.Current.Snapshot.Time, DateTimeKind.Unspecified);
        var from = request.Od is { } od ? Local(od) : now;
        if (from < now) from = now;
        if (request.Do is not { } until) return ApiAnswer.Bad(L("Nedostaje kraj (do)."));
        var end = Local(until);
        if (end <= from) return ApiAnswer.Bad(L("Kraj (do) mora biti posle početka i posle sadašnjeg trenutka."));
        if (end - from > TimeSpan.FromHours(ShedRequests.MaxHours)) return ApiAnswer.Bad(L($"Zahtev traje najviše {ShedRequests.MaxHours} sata."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.ShedRequests.AnyAsync(r => r.System == system.Name && r.Reference == reference))
            return new(StatusCodes.Status409Conflict, new Greska(L($"Zahtev {reference} već postoji. Stanje: GET {ExternalApi.Prefix}/redukcija/{reference}.")), Error: L("zahtev već postoji"));
        var row = new ShedRequestRow
        {
            Reference = reference, System = system.Name, Mw = request.Mw.Value, From = from, Until = end, SlotMinutes = request.SmenaMinuta ?? 60,
            Status = ShedStatus.Waiting, CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        db.ShedRequests.Add(row);
        await db.SaveChangesAsync();
        host.Audit(system.Name, L($"Zahtev za redukciju {reference}: {row.Mw:N1} MW od {ShowShortTime(row.From)} do {ShowShortTime(row.Until)}, čeka potvrdu dispečera"));
        return ApiAnswer.Ok(Shed(row), changed: true);
    }

    public async Task<ApiAnswer> ShedStateAsync(ExternalSystemRow system, string reference)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.ShedRequests.AsNoTracking().FirstOrDefaultAsync(r => r.System == system.Name && r.Reference == reference) is { } row
            ? ApiAnswer.Ok(Shed(row)) : NoShed(reference);
    }

    /// <summary>The EMS calls it off: a block that is off goes back on at once.</summary>
    public async Task<ApiAnswer> CancelShedAsync(ExternalSystemRow system, string reference)
    {
        await using var db = await factory.CreateDbContextAsync();
        if (await db.ShedRequests.FirstOrDefaultAsync(r => r.System == system.Name && r.Reference == reference) is not { } row) return NoShed(reference);
        if (!row.Open) return ApiAnswer.Ok(Shed(row));
        var problems = ShedRequests.Finish(row, host.Current, ShedStatus.Cancelled, L($"Opozvao {system.Name}."));
        await db.SaveChangesAsync();
        host.Audit(system.Name, L($"Zahtev za redukciju {reference} opozvan") + (problems.Count > 0 ? L($". {string.Join(" ", problems)}") : ""));
        return ApiAnswer.Ok(Shed(row), changed: true);
    }

    private static ApiAnswer NoShed(string reference) =>
        new(StatusCodes.Status404NotFound, new Greska(L($"Nema zahteva {reference}.")), Error: L($"nema zahteva {reference}"));

    private static StanjeRedukcije Shed(ShedRequestRow r) =>
        new(r.Reference, r.Status.Code(), r.Mw, r.From, r.Until, r.SlotMinutes, r.BlockOff, Math.Round(r.OffKw / 1000, 3), r.ReadBlocks().Count, r.Note);

    public async Task<ApiAnswer> CallAsync(ExternalSystemRow system, Prijava call)
    {
        if (CallKinds.FirstOrDefault(k => string.Equals(k.Text, call.Vrsta?.Trim(), StringComparison.OrdinalIgnoreCase)) is not { Text: not null } kind)
            {
            var allowed = string.Join(", ", CallKinds.Select(k => k.Text));
            return ApiAnswer.Bad(L($"Vrsta „{call.Vrsta}“ nije dozvoljena. Upiši: {allowed}."));
        }
        var answer = await desk.RecordCallAsync(system.Name, new()
        {
            Kind = kind.Kind, MeteringPoint = call.MernoMesto ?? "", Station = call.Stanica ?? "", Caller = call.Ime ?? "", Phone = call.Telefon ?? "", Address = call.Adresa ?? "", Note = call.Napomena ?? "",
        });
        if (!answer.Ok) return ApiAnswer.Bad(answer.Text);
        return ApiAnswer.Ok(new { broj = answer.Call!.Id, stanica = answer.Call.Station, izvod = NonEmpty(answer.Call.LowFeeder), prekid = answer.Call.OutageId, odgovor = answer.Text, rezim = Mode() }, changed: true);
    }

    public async Task<ApiAnswer> SupplyAsync(string? number, string? stationId)
    {
        var place = await desk.PlaceAsync(number, stationId);
        var point = NonEmpty(place.MeteringPoint);
        if (place.Station == "") return ApiAnswer.Bad(point is null ? L("Upiši merno mesto ili stanicu.") : L($"Merno mesto {point} nije u spisku iz obračuna."));
        if (desk.Station(place.Station) is not { } bus) return ApiAnswer.Bad(L($"Stanica {place.Station} ne postoji u mreži."));
        var live = host.Current.Snapshot.Topology.IsLive(bus.Index);
        var (outage, elsewhere) = await desk.OutageAtAsync(bus, place.LowFeeder);
        MeterStateRow? meter = null;
        if (point is not null)
        {
            await using var db = await factory.CreateDbContextAsync();
            meter = await db.MeterStates.AsNoTracking().FirstOrDefaultAsync(s => s.Number == point);
        }
        return ApiAnswer.Ok(new
        {
            mernoMesto = point, stanica = bus.Id, izvod = NonEmpty(place.LowFeeder), napon = live && outage is null && meter is not { Dark: true }, stanicaImaNapon = live,
            prekid = outage is null ? null : new
            {
                broj = outage.Id, pocetak = outage.StartedAt, procena = outage.EstimatedAt, uzrok = outage.Cause.Text(),
                procenaSistema = Estimate(await new OutageReports(factory).EstimateAsync(host.Current.Scope, outage, host.Current.Snapshot.Time)),
            },
            // Without the metering point it is not known whether the customer is on one of these.
            izvodiBezNapona = elsewhere,
            brojilo = meter is null ? null : new { bezNapona = meter.Dark, od = meter.Since },
            rezim = Mode(),
        });
    }

    /// <summary>The estimate of the system, apart from the one the dispatcher wrote: when, and between which moments.</summary>
    private static object? Estimate(RestorationEstimate? e) => e is null ? null : new { oko = e.Expected, od = e.Early, @do = e.Late, prekidaUOsnovi = e.Samples };

    public async Task<ApiAnswer> OutagesAsync(int hours)
    {
        if (hours is < 0 or > 168) return ApiAnswer.Bad(L("Sati mogu da budu od 0 do 168."));
        var (scope, since) = (host.Current.Scope, host.Current.Snapshot.Time.AddHours(-hours));
        await using var db = await factory.CreateDbContextAsync();
        var outages = await db.Outages.AsNoTracking().Include(o => o.Stations).Where(o => o.Scope == scope && (o.EndedAt == null || o.EndedAt >= since))
            .OrderByDescending(o => o.StartedAt).Take(500).ToListAsync();
        var estimates = outages.Any(o => o.EndedAt is null) ? await new OutageReports(factory).EstimatesAsync(scope, host.Current.Snapshot.Time) : new Dictionary<int, RestorationEstimate?>();
        return ApiAnswer.Ok(new
        {
            rezim = Mode(),
            prekidi = outages.Select(o => new
            {
                broj = o.Id, vrsta = o.Cause == OutageCause.Planned ? "planirani" : "neplanirani", uzrok = o.Cause.Text(), pocetak = o.StartedAt, kraj = o.EndedAt, izvod = NonEmpty(o.LowFeeder),
                procena = o.EstimatedAt, procenaSistema = Estimate(estimates.GetValueOrDefault(o.Id)), potrosacaBezNapona = o.CustomersOut,
                stanice = o.Stations.OrderBy(s => s.Position).Select(s => new { stanica = s.Station, naziv = s.Name, potrosaca = s.Customers, od = s.From, @do = s.To }),
            }),
        }, outages.Count);
    }

    /// <summary>Planned work that will leave customers without supply, so that the contact centre can tell them first.</summary>
    public async Task<ApiAnswer> AnnouncementsAsync(int days)
    {
        if (days is < 0 or > 60) return ApiAnswer.Bad(L("Dana može da bude od 0 do 60."));
        var engine = host.Current;
        var (scope, now) = (engine.Scope, engine.Snapshot.Time);
        var until = now.AddDays(days);
        await using var db = await factory.CreateDbContextAsync();
        var orders = (await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.NeedsIsolation && o.PlannedFrom != null && o.PlannedFrom <= until
                && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled).OrderBy(o => o.PlannedFrom).Take(500).ToListAsync())
            .Where(o => (o.PlannedTo ?? o.PlannedFrom) >= now).ToList();
        var elements = GridElement.ByIdentifier(engine.Model);
        var ids = orders.Select(o => o.Id).ToList();
        var plans = (await db.WorkPlans.AsNoTracking().Where(p => ids.Contains(p.OrderId)).ToListAsync()).ToDictionary(p => p.OrderId);
        // Customers must not hear about an outage that may still be refused or moved.
        orders.RemoveAll(o => plans.TryGetValue(o.Id, out var plan) && plan.Status is not (WorkPlanStatus.Approved or WorkPlanStatus.Active));
        var programs = plans.ToDictionary(p => p.Key, p => p.Value.Program);
        static object Station(string id, string name, int customers) => new { stanica = id, naziv = name, potrosaca = customers };
        return ApiAnswer.Ok(new
        {
            rezim = Mode(),
            najave = orders.Select(o => new
            {
                nalog = o.Id, opis = o.Title, od = o.PlannedFrom, @do = o.PlannedTo,
                stanice = programs.GetValueOrDefault(o.Id) is { } program ? program.Dark.Select(s => Station(s.Id, s.Name, s.Customers))
                    : (elements.GetValueOrDefault(o.Element)?.Affected(engine.Model) ?? []).Select(b => Station(b.Id, b.Name, b.Customers)),
                kratkiPrekidi = (programs.GetValueOrDefault(o.Id)?.Brief ?? []).Select(s => Station(s.Id, s.Name, s.Customers)),
            }),
        }, orders.Count);
    }

    private static string? NonEmpty(string text) => text == "" ? null : text;

    private string Mode() => host.Current.Scope switch { "live" => "oprema", "trial" => "proba", _ => "simulacija" };
}

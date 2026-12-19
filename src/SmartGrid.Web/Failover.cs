using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using SmartGrid.Web.Data;

namespace SmartGrid.Web;

/// <param name="Standby">Without it a second server on the same database refuses to start, as before.</param>
/// <param name="Automatic">
/// Take over by itself once the right has expired. A server at another location should not: with only two
/// locations a broken link between them looks the same as a dead server, so there the duty officer decides.
/// With a copy of the database at the other location it counts only when there is a third place, see <see cref="SiteRules"/>.
/// </param>
/// <param name="Key">What the duty officer enters on the standby page to approve a takeover.</param>
public sealed record FailoverOptions(bool Standby, bool Automatic, string? Key, TimeSpan Lease)
{
    public static FailoverOptions Read(IConfiguration configuration)
    {
        var section = configuration.GetSection("Failover");
        var seconds = section.GetValue<double?>("LeaseSeconds") ?? ControlLease.DefaultDuration.TotalSeconds;
        if (seconds is < 3 or > 300) throw new InvalidOperationException("Failover:LeaseSeconds must be between 3 and 300.");
        var key = section["Key"] is { Length: > 0 } text ? text : null;
        if (key is { Length: < 12 }) throw new InvalidOperationException("Failover:Key must have at least 12 characters.");
        return new(section.GetValue("Standby", true), section.GetValue("Automatic", true), key, TimeSpan.FromSeconds(seconds));
    }
}

/// <summary>
/// A standby server waits here, before anything of the region is loaded, until it may control the region. Meanwhile it
/// answers on its addresses with a page that says who controls the region, so dispatchers know where to go.
/// </summary>
/// <param name="site">When the other location has a database of its own.</param>
public sealed class Standby(ControlLease lease, FailoverOptions options, string region, ILogger logger, SecondSite? site = null)
{
    private readonly Lock _gate = new();
    private LeaseInfo? _seen;
    private string? _problem;
    private bool _waitsForApproval;
    private string? _approvedBy;
    private readonly DateTime _since = DateTime.UtcNow;

    // With another location only.
    private SiteDecision? _decision;
    private bool _copy;
    private (long Epoch, DateTime ExpiresAt)? _sign;
    private long _signAt;
    private long? _promotedAt;

    /// <param name="urls">Addresses of the server, or nothing when it has none, as in tests.</param>
    /// <param name="kestrel">Addresses with their certificates, which win over <paramref name="urls"/> as they do in the application.</param>
    public async Task WaitForControlAsync(string? urls, CancellationToken cancel, IConfigurationSection? kestrel = null, bool requireHttps = false)
    {
        if (site is null ? await lease.TryTakeAsync(cancel) : await TryTakeAsync(site, cancel)) return;
        if (site is null && !options.Standby) throw new InvalidOperationException("Another server already works with this database.");

        logger.LogWarning("Another server controls this region. Waiting as its standby.");
        if (kestrel?.GetSection("Endpoints").GetChildren().Any() != true) kestrel = null;
        await using var page = urls is { Length: > 0 } || kestrel is not null ? await StartPageAsync(urls, kestrel, requireHttps, cancel) : null;
        var poll = TimeSpan.FromSeconds(Math.Clamp(lease.Duration.TotalSeconds / 10, 0.5, 2));
        for (var first = true; ; first = false)
        {
            if (!first) await Task.Delay(poll, cancel);
            try
            {
                if (site is not null)
                {
                    if (await TryTakeAsync(site, cancel)) return;
                    continue;
                }
                var seen = await lease.ReadAsync(cancel);
                bool allowed;
                lock (_gate)
                {
                    (_seen, _problem) = (seen, null);
                    allowed = options.Automatic || seen is null || seen.Location == lease.Location || _approvedBy is not null;
                    _waitsForApproval = seen is { Expired: true } && !allowed;
                }
                if (seen is not null && !seen.Expired || !allowed) continue;
                if (!await lease.TryTakeAsync(cancel)) continue;
                logger.LogWarning("Taking over the control of the region from {Previous}{Approval}", seen?.Name ?? "nobody",
                    _approvedBy is null ? "" : $", approved by {_approvedBy}");
                return;
            }
            catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex))
            {
                // A copy that was not looked at says nothing about how long the other location has been silent.
                _sign = null;
                lock (_gate) (_problem, _waitsForApproval) = (L("Baza oblasti se ne javlja."), false);
            }
        }
    }

    /// <summary>One look at both locations and, when the rules allow it, the takeover.</summary>
    private async Task<bool> TryTakeAsync(SecondSite site, CancellationToken cancel)
    {
        var own = await site.ReadOwnAsync(cancel);
        var sign = own.Lease is { } l ? (l.Epoch, l.ExpiresAt) : default;
        if (_sign != sign) (_sign, _signAt) = (sign, Stopwatch.GetTimestamp());
        var silence = Stopwatch.GetElapsedTime(_signAt);
        var (peerTask, voteTask) = (site.TryReadPeerAsync(true, cancel), site.TryReadVoteAsync(cancel));
        var (peer, (witness, vote)) = (await peerTask, await voteTask);

        var rules = site.Rules(options.Automatic);
        // The copy was made the main database a moment ago, only its right has not been taken yet.
        var decision = !own.Replica && own.Lease is { } left && left.Epoch == _promotedAt ? new(SiteStep.Take, L("Ovaj server preuzima upravljanje."))
            : own.Replica ? rules.Copy(own, silence, peer, witness, vote) : rules.Main(own, peer, witness, vote);
        string? approvedBy;
        lock (_gate)
        {
            // The right written here says nothing any more when the other database is the main one.
            (_seen, _decision, _copy) = (peer is { Replica: false, Lease: { } there } ? there : own.Lease, decision, own.Replica);
            if (decision.Step == SiteStep.Wait) _approvedBy = null; // what was approved is no longer so
            (_waitsForApproval, approvedBy) = (decision.Step == SiteStep.Ask, _approvedBy);
            if (decision.Step != SiteStep.Take && approvedBy is null) _problem = null;
        }
        if (decision.Step == SiteStep.Wait || decision.Step == SiteStep.Ask && approvedBy is null) return false;

        var offered = own.Lease?.OfferedTo == lease.Location;
        var voted = await site.TryTakeVoteAsync(true, cancel);
        // Without people and without an offer a copy needs the third place at this very moment, not a second ago.
        if (voted == false || voted is null && own.Replica && !offered && approvedBy is null) return false;
        if (voted == true) site.HoldVote();
        var taken = false;
        try
        {
            logger.LogWarning("Taking over from {Previous}{Approval}. {Reason}", own.Lease?.Name ?? "nobody", approvedBy is null ? "" : $", approved by {approvedBy}", decision.Text);
            if (own.Replica)
            {
                if (await site.PromoteAsync(cancel) is { } problem)
                {
                    logger.LogError("The copy did not become the main database: {Problem}", problem);
                    lock (_gate) _problem = problem;
                    return false;
                }
                _promotedAt = own.Lease?.Epoch;
            }
            // Also when an administrator has made the copy the main database by hand.
            if (own.Lease is { } from && !offered && (approvedBy is not null || from.Location != "" && from.Location != lease.Location)) await site.MarkTakeoverAsync(from, cancel);
            return taken = await lease.TryTakeAsync(cancel);
        }
        finally
        {
            if (!taken) site.StopHoldingVote();
        }
    }

    /// <summary>Who approved a takeover by hand, if anybody did.</summary>
    public string? ApprovedBy
    {
        get { lock (_gate) return _approvedBy; }
    }

    private async Task<WebApplication> StartPageAsync(string? urls, IConfigurationSection? kestrel, bool requireHttps, CancellationToken cancel)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrelHttpsConfiguration();
        if (kestrel is not null) builder.WebHost.ConfigureKestrel(o => o.Configure(kestrel));
        else builder.WebHost.UseUrls(urls!);
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.MapGet("/stanje-cvora", () => Results.Json(Status(), statusCode: StatusCodes.Status503ServiceUnavailable));
        app.MapPost("/preuzimanje", async (HttpRequest request) =>
        {
            if (requireHttps && !request.IsHttps) return Html(L("Preuzimanje se odobrava samo preko HTTPS-a. Otvori ovu stranicu na adresi koja počinje sa https."));
            var form = await request.ReadFormAsync();
            var message = Approve(form["kljuc"].ToString(), form["ime"].ToString().Trim());
            // Guessing the key takes a second a try.
            if (message == WrongKey) await Task.Delay(TimeSpan.FromSeconds(1));
            return Html(message);
        });
        app.MapFallback(() => Html(null));
        await app.StartAsync(cancel);
        return app;
    }

    private static string WrongKey => L("Ključ nije ispravan.");

    private object Status()
    {
        lock (_gate) return new { uloga = "rezervni", server = lease.Name, lokacija = lease.Location, upravlja = _seen?.Name, pravoDo = _seen?.ExpiresAt, cekaOdobrenje = _waitsForApproval,
            kopija = _copy, opis = _problem ?? _decision?.Text };
    }

    /// <summary>What the duty officer sent from the standby page, and the answer shown to them.</summary>
    public string Approve(string key, string who)
    {
        if (options.Key is null) return L("Preuzimanje ne može da se odobri sa ove strane jer ključ nije podešen.");
        if (who.Length is 0 or > 100) return L("Upiši ime dežurnog koji odobrava preuzimanje.");
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(options.Key)))
        {
            logger.LogWarning("Wrong key for approving a takeover, given as {Who}", who);
            return WrongKey;
        }
        lock (_gate)
        {
            if (site is not null && !_waitsForApproval) return L("Preuzimanje sada nije moguće ili nije potrebno. Pogledaj stanje ispod.");
            if (site is null && _seen is { Expired: false }) return L($"Server {_seen.Name} se i dalje javlja, pa preuzimanje nije potrebno.");
            _approvedBy = who;
        }
        logger.LogWarning("Takeover approved by {Who}", who);
        return L("Preuzimanje je odobreno. Server se pokreće, a stranica će se uskoro otvoriti.");
    }

    private IResult Html(string? message)
    {
        string text, form = "", refresh = """<meta http-equiv="refresh" content="5;url=/">""";
        lock (_gate)
        {
            var culture = CultureInfo.GetCultureInfo("sr-Latn-RS");
            string At(DateTime utc) => utc.ToLocalTime().ToString("dd.MM.yyyy. HH:mm:ss", culture);
            text = _problem ?? (_decision is { } decided && _approvedBy is { } by ? L($"{decided.Text} Dežurni {by} je odobrio prelazak, pa ovaj server preuzima upravljanje.") : _decision?.Text) ?? (_seen switch
            {
                null => L("Nijedan server još nije preuzeo upravljanje."),
                { Expired: false } s => L($"Oblašću upravlja server {s.Name}{Where(s.Location)}. On produžava pravo na upravljanje, a ono sada važi do {At(s.ExpiresAt)}."),
                var s when _approvedBy is not null => L($"Server {s.Name}{Where(s.Location)} se ne javlja od {At(s.ExpiresAt)}. Dežurni {_approvedBy} je odobrio preuzimanje, pa ovaj server preuzima upravljanje."),
                var s when _waitsForApproval => L($"Server {s.Name}{Where(s.Location)} se ne javlja od {At(s.ExpiresAt)}. Ovaj server je na drugoj lokaciji, pa upravljanje preuzima tek kada to odobri dežurni."),
                var s => L($"Server {s.Name}{Where(s.Location)} se ne javlja od {At(s.ExpiresAt)}. Ovaj server preuzima upravljanje."),
            });
            // The page must not reload while the duty officer is typing the key.
            if (_waitsForApproval && _approvedBy is null && options.Key is not null) refresh = "";
            if (_waitsForApproval && _approvedBy is null)
                form = options.Key is null
                    ? "<p>" + L("Ključ za odobrenje nije podešen (Failover:Key), pa se preuzimanje odobrava ponovnim pokretanjem sa Failover:Automatic=true.") + "</p>"
                    : $$"""
                      <form method="post" action="/preuzimanje">
                      <label>{{L("Ime dežurnog")}} <input name="ime" maxlength="100" required></label>
                      <label>{{L("Ključ za preuzimanje")}} <input name="kljuc" type="password" required></label>
                      <button>{{L("Odobri preuzimanje")}}</button>
                      <p class="note">{{L("Odobri tek kada si siguran da server na drugoj lokaciji ne upravlja, na primer kada je potvrđeno da je ugašen. Inače bi dve lokacije mogle da upravljaju istom mrežom.")}}</p>
                      COPY</form>
                      """.Replace("COPY", _copy ? "<p class=\"note\">" + L("Kopija baze na ovoj lokaciji tada postaje glavna. Ono što je na drugoj lokaciji upisano posle poslednjeg kopiranja ovde neće postojati, a baza te lokacije mora ponovo da se napravi kao kopija ove.") + "</p>" : "");
        }
        var notice = message is null ? "" : $"<p class=\"notice\" role=\"status\">{WebUtility.HtmlEncode(message)}</p>";
        var waiting = WebUtility.HtmlEncode(L($"Ovaj server ({lease.Name}{Where(lease.Location)}) čeka od {_since.ToLocalTime():HH:mm:ss}."));
        var html = $$"""
            <!DOCTYPE html><html lang="{{SmartGrid.Core.Lang.Current.Code}}" dir="{{(SmartGrid.Core.Lang.Current.RightToLeft ? "rtl" : "ltr")}}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width">
            {{refresh}}<title>{{L("Rezervni server")}} – Ethernal Smart Grid</title>
            <style>body{font:16px/1.5 "Segoe UI",Arial,sans-serif;margin:0;color:#111;background:#f6f7f9}main{max-width:640px;margin:10vh auto;padding:28px;background:#fff;border:1px solid #d5d8dd;border-radius:8px}
            h1{font-size:22px;margin:0 0 12px}.muted,.note{color:#555b64;font-size:14px}.notice{padding:10px 12px;background:#fff4d6;border-radius:6px}
            form{display:grid;gap:10px;margin-top:16px}input{display:block;width:100%;padding:8px;font:inherit;box-sizing:border-box}button{justify-self:start;padding:8px 16px;font:inherit}</style></head>
            <body><main><h1>{{L("Rezervni server")}}{{WebUtility.HtmlEncode(region)}}</h1>
            {{notice}}<p>{{WebUtility.HtmlEncode(text)}}</p>{{form}}
            <p class="muted">{{waiting}} {{(refresh == "" ? L("Osveži stranicu da vidiš novo stanje.") : L("Stranica se sama osvežava."))}}</p></main></body></html>
            """;
        return Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, StatusCodes.Status503ServiceUnavailable);
    }

    private static string Where(string location) => location == "" ? "" : L($" na lokaciji {location}");
}

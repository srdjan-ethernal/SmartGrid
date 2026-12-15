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
public sealed class Standby(ControlLease lease, FailoverOptions options, string region, ILogger logger)
{
    private readonly Lock _gate = new();
    private LeaseInfo? _seen;
    private string? _problem;
    private bool _waitsForApproval;
    private string? _approvedBy;
    private readonly DateTime _since = DateTime.UtcNow;

    /// <param name="urls">Addresses of the server, or nothing when it has none, as in tests.</param>
    /// <param name="kestrel">Addresses with their certificates, which win over <paramref name="urls"/> as they do in the application.</param>
    public async Task WaitForControlAsync(string? urls, CancellationToken cancel, IConfigurationSection? kestrel = null, bool requireHttps = false)
    {
        if (await lease.TryTakeAsync(cancel)) return;
        if (!options.Standby) throw new InvalidOperationException("Another server already works with this database.");

        logger.LogWarning("Another server controls this region. Waiting as its standby.");
        if (kestrel?.GetSection("Endpoints").GetChildren().Any() != true) kestrel = null;
        await using var page = urls is { Length: > 0 } || kestrel is not null ? await StartPageAsync(urls, kestrel, requireHttps, cancel) : null;
        var poll = TimeSpan.FromSeconds(Math.Clamp(lease.Duration.TotalSeconds / 10, 0.5, 2));
        for (var first = true; ; first = false)
        {
            if (!first) await Task.Delay(poll, cancel);
            try
            {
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
                lock (_gate) _problem = "Baza oblasti se ne javlja.";
            }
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
            if (requireHttps && !request.IsHttps) return Html("Preuzimanje se odobrava samo preko HTTPS-a. Otvori ovu stranicu na adresi koja počinje sa https.");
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

    private const string WrongKey = "Ključ nije ispravan.";

    private object Status()
    {
        lock (_gate) return new { uloga = "rezervni", server = lease.Name, lokacija = lease.Location, upravlja = _seen?.Name, pravoDo = _seen?.ExpiresAt, cekaOdobrenje = _waitsForApproval };
    }

    /// <summary>What the duty officer sent from the standby page, and the answer shown to them.</summary>
    public string Approve(string key, string who)
    {
        if (options.Key is null) return "Preuzimanje ne može da se odobri sa ove strane jer ključ nije podešen.";
        if (who.Length is 0 or > 100) return "Upiši ime dežurnog koji odobrava preuzimanje.";
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(options.Key)))
        {
            logger.LogWarning("Wrong key for approving a takeover, given as {Who}", who);
            return WrongKey;
        }
        lock (_gate)
        {
            if (_seen is { Expired: false }) return $"Server {_seen.Name} se i dalje javlja, pa preuzimanje nije potrebno.";
            _approvedBy = who;
        }
        logger.LogWarning("Takeover approved by {Who}", who);
        return "Preuzimanje je odobreno. Server se pokreće, a stranica će se uskoro otvoriti.";
    }

    private IResult Html(string? message)
    {
        string text, form = "", refresh = """<meta http-equiv="refresh" content="5;url=/">""";
        lock (_gate)
        {
            var culture = CultureInfo.GetCultureInfo("sr-Latn-RS");
            string At(DateTime utc) => utc.ToLocalTime().ToString("dd.MM.yyyy. HH:mm:ss", culture);
            text = _problem ?? (_seen switch
            {
                null => "Nijedan server još nije preuzeo upravljanje.",
                { Expired: false } s => $"Oblašću upravlja server {s.Name}{Where(s.Location)}. On produžava pravo na upravljanje, a ono sada važi do {At(s.ExpiresAt)}.",
                var s when _approvedBy is not null => $"Server {s.Name}{Where(s.Location)} se ne javlja od {At(s.ExpiresAt)}. Dežurni {_approvedBy} je odobrio preuzimanje, pa ovaj server preuzima upravljanje.",
                var s when _waitsForApproval => $"Server {s.Name}{Where(s.Location)} se ne javlja od {At(s.ExpiresAt)}. Ovaj server je na drugoj lokaciji, pa upravljanje preuzima tek kada to odobri dežurni.",
                var s => $"Server {s.Name}{Where(s.Location)} se ne javlja od {At(s.ExpiresAt)}. Ovaj server preuzima upravljanje.",
            });
            // The page must not reload while the duty officer is typing the key.
            if (_waitsForApproval && _approvedBy is null && options.Key is not null) refresh = "";
            if (_waitsForApproval && _approvedBy is null)
                form = options.Key is null
                    ? "<p>Ključ za odobrenje nije podešen (Failover:Key), pa se preuzimanje odobrava ponovnim pokretanjem sa Failover:Automatic=true.</p>"
                    : """
                      <form method="post" action="/preuzimanje">
                      <label>Ime dežurnog <input name="ime" maxlength="100" required></label>
                      <label>Ključ za preuzimanje <input name="kljuc" type="password" required></label>
                      <button>Odobri preuzimanje</button>
                      <p class="note">Odobri tek kada si siguran da server na drugoj lokaciji ne upravlja, na primer kada je potvrđeno da je ugašen. Inače bi dve lokacije mogle da upravljaju istom mrežom.</p>
                      </form>
                      """;
        }
        var notice = message is null ? "" : $"<p class=\"notice\" role=\"status\">{WebUtility.HtmlEncode(message)}</p>";
        var html = $$"""
            <!DOCTYPE html><html lang="sr-Latn"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width">
            {{refresh}}<title>Rezervni server – Smart Grid DMS</title>
            <style>body{font:16px/1.5 "Segoe UI",Arial,sans-serif;margin:0;color:#111;background:#f6f7f9}main{max-width:640px;margin:10vh auto;padding:28px;background:#fff;border:1px solid #d5d8dd;border-radius:8px}
            h1{font-size:22px;margin:0 0 12px}.muted,.note{color:#555b64;font-size:14px}.notice{padding:10px 12px;background:#fff4d6;border-radius:6px}
            form{display:grid;gap:10px;margin-top:16px}input{display:block;width:100%;padding:8px;font:inherit;box-sizing:border-box}button{justify-self:start;padding:8px 16px;font:inherit}</style></head>
            <body><main><h1>Rezervni server{{WebUtility.HtmlEncode(region)}}</h1>
            {{notice}}<p>{{WebUtility.HtmlEncode(text)}}</p>{{form}}
            <p class="muted">Ovaj server ({{WebUtility.HtmlEncode(lease.Name)}}{{WebUtility.HtmlEncode(Where(lease.Location))}}) čeka od {{_since.ToLocalTime():HH:mm:ss}}. {{(refresh == "" ? "Osveži stranicu da vidiš novo stanje." : "Stranica se sama osvežava.")}}</p></main></body></html>
            """;
        return Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, StatusCodes.Status503ServiceUnavailable);
    }

    private static string Where(string location) => location == "" ? "" : $" na lokaciji {location}";
}

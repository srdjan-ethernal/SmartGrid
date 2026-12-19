using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using SmartGrid.Web.Integrations;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Upkeep;

/// <param name="Until">Local time.</param>
public sealed record ServedCertificate(string Subject, string Issuer, DateTime Until);

/// <summary>How people and other systems reach this server, and whether anybody on the way can read what they send.</summary>
public sealed class Transport(IServer server, SecurityOptions security, ILogger<Transport> logger)
{
    private volatile ServedCertificate? _certificate;

    public bool Required => security.RequireHttps;

    /// <summary>The one that browsers get, null when this server has none or could not be asked.</summary>
    public ServedCertificate? Certificate => _certificate;

    private IReadOnlyList<BindingAddress> Addresses =>
        [.. (server.Features.Get<IServerAddressesFeature>()?.Addresses ?? []).Select(BindingAddress.Parse)];

    public bool HasHttps => Addresses.Any(IsHttps);

    /// <summary>Other computers can reach it without encryption.</summary>
    public bool OpenToNetwork => !Required && Addresses.Any(a => !IsHttps(a) && !IsLoopback(a));

    public int HttpsPort => Addresses.FirstOrDefault(IsHttps)?.Port ?? 443;

    private static bool IsHttps(BindingAddress a) => a.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);

    private static bool IsLoopback(BindingAddress a) => a.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(a.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));

    /// <summary>Asks itself, as a browser would. That also shows a renewed certificate that the server has not taken over.</summary>
    public async Task RefreshAsync(CancellationToken cancel)
    {
        if (Addresses.FirstOrDefault(IsHttps) is not { } address)
        {
            _certificate = null;
            return;
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var host = IPAddress.TryParse(address.Host.Trim('[', ']'), out var ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any) ? ip : IPAddress.Loopback;
            using var client = new TcpClient(host.AddressFamily);
            await client.ConnectAsync(host, address.Port, limit.Token);
            // It is only looked at. Nothing is sent, so it does not have to be trusted.
            await using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, limit.Token);
            if (tls.RemoteCertificate is null) return;
            using var certificate = new X509Certificate2(tls.RemoteCertificate);
            _certificate = new(certificate.GetNameInfo(X509NameType.SimpleName, false), certificate.GetNameInfo(X509NameType.SimpleName, true), certificate.NotAfter);
        }
        catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException || ex is OperationCanceledException && !cancel.IsCancellationRequested)
        {
            logger.LogWarning("This server's own certificate could not be read: {Reason}", ex.Message);
        }
    }

    /// <summary>
    /// With Security:RequireHttps a page asked for without encryption is sent to the encrypted one. Other systems are
    /// refused instead: their key has already travelled in the open, and a redirect would hide that from them.
    /// </summary>
    public async Task EnforceAsync(HttpContext context, RequestDelegate next)
    {
        if (!Required || context.Request.IsHttps)
        {
            await next(context);
            return;
        }
        var request = context.Request;
        if (request.Path.StartsWithSegments(ExternalApi.Prefix) || !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new Greska(L("Server prima podatke samo preko HTTPS-a. Ako je poslat ključ, zameni ga, jer je putovao nezaštićen.")));
            return;
        }
        var port = HttpsPort;
        var host = port == 443 ? new HostString(request.Host.Host) : new HostString(request.Host.Host, port);
        context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
        context.Response.Headers.Location = $"https://{host}{request.PathBase}{request.Path}{request.QueryString}";
    }
}

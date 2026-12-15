using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Endpoints;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Scada;
using SmartGrid.Web;
using SmartGrid.Web.Components;
using SmartGrid.Web.Components.Center;
using SmartGrid.Web.Components.Pages;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;

var culture = CultureInfo.GetCultureInfo("sr-Latn-RS");
CultureInfo.DefaultThreadCurrentCulture = culture;
CultureInfo.DefaultThreadCurrentUICulture = culture;

var builder = WebApplication.CreateBuilder(args);
var services = builder.Services;

// ---- database -------------------------------------------------------------------------------------
var node = NodeOptions.Read(builder.Configuration);
services.AddSingleton(node);
services.AddSingleton(TimeProvider.System);
services.AddDmsDatabase(builder.Configuration, builder.Environment.ContentRootPath);
services.AddSingleton<DutyRoster>();

if (node.IsCenter)
{
    services.AddSingleton<CenterExchange>();
    services.AddSingleton<IAuditLog, CenterLog>();
    services.AddScoped<CenterDesk>();
}
else
{
    services.AddSingleton<GridStore>();
    services.AddSingleton<PersistenceHealth>();
    services.AddSingleton<WorkFeed>();
    services.AddSingleton<OutageReports>();
    services.AddSingleton<AssetReports>();
    services.AddSingleton(p => new GridHost(p.GetRequiredService<GridStore>().Load()));
    services.AddSingleton<IAuditLog>(p => p.GetRequiredService<GridHost>());
    services.AddSingleton<GridHandover>();
    services.AddScoped(p => p.GetRequiredService<GridHost>().Current);
    services.AddScoped<NetworkAdministration>();
    services.AddScoped<ScadaAdministration>();
    services.AddScoped<OutageDesk>();
    services.AddScoped<WorkOrders>();
    services.AddScoped<AssetDesk>();
    services.AddScoped<DutyDesk>();
    services.AddScoped<OperatorConsole>();
    services.AddSingleton<ScadaService>();
    services.AddHttpClient(RegionLink.Client, c => c.Timeout = TimeSpan.FromSeconds(10))
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
    services.AddSingleton<RegionLink>();
    // Services stop in reverse order: the centre, the equipment and the clock first, then one last save.
    services.AddHostedService<GridPersistence>();
    services.AddHostedService<GridClock>();
    services.AddHostedService(p => p.GetRequiredService<ScadaService>());
    services.AddHostedService(p => p.GetRequiredService<RegionLink>());
}

// ---- users ----------------------------------------------------------------------------------------
services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
services.ConfigureApplicationCookie(o =>
{
    o.Cookie.Name = "SmartGridDms" + node.Suffix;
    o.LoginPath = "/nalog/prijava";
    o.AccessDeniedPath = "/nalog/bez-prava";
    o.ReturnUrlParameter = "povratak";
    o.ExpireTimeSpan = TimeSpan.FromHours(12); // one shift
    o.SlidingExpiration = true;
});
services.AddIdentityCore<DmsUser>(o =>
    {
        // Length matters more than symbols that end up on a sticky note.
        o.Password.RequiredLength = 10;
        o.Password.RequiredUniqueChars = 5;
        o.Password.RequireDigit = o.Password.RequireLowercase = o.Password.RequireUppercase = o.Password.RequireNonAlphanumeric = false;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
    })
    .AddEntityFrameworkStores<DmsDb>()
    .AddSignInManager<DmsSignInManager>()
    .AddClaimsPrincipalFactory<DmsClaimsFactory>()
    .AddErrorDescriber<SerbianIdentityErrors>()
    .AddDefaultTokenProviders();
services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.FromMinutes(1));
services.AddScoped<ISecurityStampValidator, DmsStampValidator>();
// Everything needs a signed-in user unless it says otherwise.
services.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
services.AddCascadingAuthenticationState();
services.AddScoped<AuthenticationStateProvider, DmsAuthenticationStateProvider>();
services.AddScoped<AccessGuard>();
services.AddScoped<UserAdministration>();

// A sign-in holds only on the server where it was made, also when several of them run on one computer.
if (node.Suffix != "")
{
    services.AddDataProtection().SetApplicationName("SmartGridDms" + node.Suffix);
    services.AddAntiforgery(o => o.Cookie.Name = "SmartGridDms-af" + node.Suffix);
}
services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();

if (app.Services.GetService<NodeLock>() is { } nodeLock && !await nodeLock.HoldAsync(CancellationToken.None))
    throw new InvalidOperationException("Another server already works with this database.");
using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<DmsDb>().Database.Migrate();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseRequestLocalization(o => o.SetDefaultCulture(culture.Name).AddSupportedCultures(culture.Name).AddSupportedUICultures(culture.Name));
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAuthentication();
app.UseAuthorization();
// A password handed out by an administrator opens nothing except the page where it is changed.
app.Use((context, next) =>
{
    if (context.User.HasClaim(c => c.Type == DmsClaims.MustChangePassword)
        && context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is null
        && !context.Request.Path.StartsWithSegments("/nalog"))
    {
        context.Response.Redirect("/nalog/lozinka");
        return Task.CompletedTask;
    }
    return next(context);
});
// The centre has no network, and a region has nothing of the centre. Account pages belong to both.
app.Use((context, next) =>
{
    if (node.IsCenter && context.Request.Path == "/")
    {
        context.Response.Redirect("/centar");
        return Task.CompletedTask;
    }
    var page = context.GetEndpoint()?.Metadata.GetMetadata<ComponentTypeMetadata>()?.Type;
    var foreign = node.IsCenter ? page?.Namespace == typeof(Home).Namespace && page != typeof(NotFound) && page != typeof(Error) : page?.Namespace == typeof(CenterPage).Namespace;
    if (!foreign) return next(context);
    context.Response.StatusCode = StatusCodes.Status404NotFound;
    return Task.CompletedTask;
});
app.UseAntiforgery();

app.MapStaticAssets().AllowAnonymous();
app.MapPost("/nalog/odjava", async (SignInManager<DmsUser> signIn, IAuditLog host, HttpContext context, [FromForm] string? _) =>
{
    if (context.User.Identity?.Name is { } name) host.Audit(name, "Odjava");
    await signIn.SignOutAsync();
    return Results.LocalRedirect("/nalog/prijava");
});
if (node.IsCenter) app.MapPost(Exchange.Path, (HttpRequest request, RegionReport report, CenterExchange exchange, CancellationToken cancel) =>
    exchange.ReceiveAsync(request.Headers[Exchange.CodeHeader], request.Headers[Exchange.KeyHeader], report, cancel))
    .AllowAnonymous().WithMetadata(new SkipStatusCodePagesAttribute()); // a region has to see why it was refused
else MapFiles(app);

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();

static void MapFiles(WebApplication app)
{
    // Excel files: the sample shows how to fill one in, the active network can be corrected and imported again.
    var administrators = new AuthorizeAttribute { Roles = Roles.Administrator };
    app.MapGet("/uvoz/primer.xlsx", () => Workbook(SampleGrid.Create(), "Primer mreže")).RequireAuthorization(administrators);
    app.MapGet("/uvoz/primer-napajanje.xlsx", () => Workbook(SampleGrid.CreateWithSupply(), "Primer mreže sa napajanjem")).RequireAuthorization(administrators);
    app.MapGet("/uvoz/aktivna.xlsx", (GridHost host) => Workbook(host.World.Network, host.World.Network.Name)).RequireAuthorization(administrators);
    app.MapGet("/scada/predlog.xlsx", (GridHost host) => File(ExcelSignals.Export(ScadaConfig.Propose(host.World.Network)), "Signali - predlog")).RequireAuthorization(administrators);
    app.MapGet("/scada/spisak.xlsx", async (DmsDb db) => GridStore.ReadSignals(await db.Scada.AsNoTracking().FirstOrDefaultAsync()) is { } signals
        ? File(ExcelSignals.Export(signals), "Signali") : Results.NotFound()).RequireAuthorization(administrators);
    app.MapGet("/prekidi/izvestaj.xlsx", async (DateOnly od, [FromQuery(Name = "do")] DateOnly until, GridHost host, OutageReports reports) =>
    {
        if (until < od || until.Year > 9000) return Results.BadRequest();
        var (engine, mode) = (host.Current, host.World.Mode);
        var report = await reports.ComputeAsync(engine.Scope, engine.Model.TotalCustomers, od.ToDateTime(default), until.AddDays(1).ToDateTime(default), engine.Snapshot.Time);
        return File(OutageReports.Export(report, engine.Model.Name, ScadaAdministration.Name(mode)), $"Prekidi {od:yyyy-MM-dd} do {until:yyyy-MM-dd}");
    });
    app.MapGet("/oprema/spisak.xlsx", async (GridHost host, AssetReports reports) =>
    {
        var (engine, mode) = (host.Current, host.World.Mode);
        var book = await reports.ReadAsync(engine);
        return File(AssetReports.Export(book, engine.Model.Name, ScadaAdministration.Name(mode)), $"Oprema {book.Today:yyyy-MM-dd}");
    });
    static IResult Workbook(GridModel model, string name) => File(ExcelNetwork.Export(model), name);
    static IResult File(byte[] workbook, string name) => Results.File(workbook,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"{name}.xlsx");
}

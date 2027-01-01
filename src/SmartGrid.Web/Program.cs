using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Endpoints;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Scada;
using SmartGrid.Web;
using SmartGrid.Web.Components;
using SmartGrid.Web.Components.Center;
using SmartGrid.Web.Components.Field;
using SmartGrid.Web.Components.Grid;
using SmartGrid.Web.Components.Pages;
using SmartGrid.Web.Data;
using SmartGrid.Web.Installation;
using SmartGrid.Web.Integrations;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;
using SmartGrid.Web.Training;
using SmartGrid.Web.Upkeep;


// On a server the settings are outside the folder of the program, so that a new version does not touch them.
args = Commands.Normalize(args);
var settings = new ConfigurationBuilder().AddCommandLine(args).Build()[ServerFiles.Settings];
var builder = settings is null ? WebApplication.CreateBuilder(args)
    : WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
// What is given by hand still counts more than the file.
try { if (settings is not null) builder.Configuration.AddJsonFile(Path.GetFullPath(settings), optional: false).AddCommandLine(args); }
catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Podešavanja {settings} ne mogu da se pročitaju. {ex.GetBaseException().Message}");
    Environment.ExitCode = 1;
    return;
}
var services = builder.Services;
// The language of the settings from the start, for the commands and the waiting server; the one chosen in the database follows.
Lang.Use(builder.Configuration[LanguageDesk.Setting] ?? Lang.Default);

if (await Commands.RunAsync(builder.Configuration, builder.Environment.ContentRootPath) is { } exitCode)
{
    Environment.ExitCode = exitCode;
    return;
}

// ---- database -------------------------------------------------------------------------------------
var node = NodeOptions.Read(builder.Configuration);
services.AddSingleton(node);
services.AddSingleton(TimeProvider.System);
services.AddDmsDatabase(builder.Configuration, builder.Environment.ContentRootPath);
services.AddSingleton<DutyRoster>();

// Backups and the state of the server, the same in a region and in the centre.
services.AddSingleton(BackupOptions.Read(builder.Configuration, builder.Environment.ContentRootPath));
services.AddSingleton<Backups>();
services.AddSingleton<Transport>();
services.AddSingleton<UpkeepState>();
services.Configure<HostOptions>(o => o.ShutdownTimeout = DatabaseSetup.GoodBye);
services.AddScoped<UpkeepDesk>();
services.AddScoped<LanguageDesk>();
services.AddScoped<TextCorrectionDesk>();
// Letters of every language go into the pages as they are, not as &#x...; codes.
services.AddWebEncoders(o => o.TextEncoderSettings = new System.Text.Encodings.Web.TextEncoderSettings(System.Text.Unicode.UnicodeRanges.All));
if (builder.Configuration[RunningInstance.Setting] is { Length: > 0 } serviceFolder)
    services.AddSingleton(p => new RunningInstance(serviceFolder, p.GetRequiredService<IHostApplicationLifetime>(), p.GetRequiredService<ILogger<RunningInstance>>()));

if (node.IsCenter)
{
    services.AddSingleton<CenterExchange>();
    services.AddSingleton<IAuditLog, CenterLog>();
    services.AddScoped<CenterDesk>();
    services.AddScoped<CenterWork>();
}
else
{
    services.AddSingleton(new ScadaOptions(builder.Configuration.GetValue("Scada:ReadOnly", false),
        builder.Configuration.GetValue("Scada:Rollout", RolloutPolicy.Equipment)));
    services.AddSingleton<GridStore>();
    services.AddSingleton<PersistenceHealth>();
    services.AddSingleton<WorkFeed>();
    services.AddSingleton<OutageReports>();
    services.AddSingleton<Drafts<NetworkFile>>();
    services.AddSingleton<Drafts<DataReport>>();
    services.AddSingleton<PlantReports>();
    services.AddSingleton<LoadForecaster>();
    services.AddSingleton<ModelBook>();
    services.AddSingleton(LanguageOptions.Read(builder.Configuration));
    // Straight to the model, never through a proxy or to another address it may point to.
    services.AddHttpClient(LanguageModel.Client).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
    services.AddSingleton<LanguageModel>();
    services.AddSingleton<ModelReader>();
    services.AddScoped<ModelDesk>();
    services.AddScoped<Assistant>();
    services.AddSingleton<ProposalCache>();
    services.AddScoped<ProposalDesk>();
    services.AddScoped<HandoverWriter>();
    services.AddScoped<DayPlanDesk>();
    services.AddSingleton<SecondLook>();
    services.AddSingleton<PlanDecisions>();
    services.AddSingleton<RecordIndex>();
    services.AddScoped<RecordSearch>();
    services.AddSingleton<JobHistory>();
    services.AddScoped<JobDesk>();
    services.AddScoped<PeriodStory>();
    if (builder.Configuration["Models:Watch"] != "Off")
    {
        services.AddHostedService<ModelWatch>();
        services.AddHostedService<LanguageServer>();
    }
    services.AddScoped<ForecastDesk>();
    services.AddSingleton<AssetReports>();
    services.AddSingleton(p =>
    {
        var store = p.GetRequiredService<GridStore>();
        var world = store.Load();
        store.ApplyRollout(world);
        return new GridHost(world);
    });
    services.AddSingleton<IAuditLog>(p => p.GetRequiredService<GridHost>());
    services.AddSingleton<Retention>();
    services.AddSingleton<GridHandover>();
    services.AddScoped(p => p.GetRequiredService<GridHost>().Current);
    services.AddScoped<NetworkAdministration>();
    services.AddScoped<ScadaAdministration>();
    services.AddScoped<OutageDesk>();
    services.AddScoped<WorkOrders>();
    services.AddScoped<AssetDesk>();
    services.AddScoped<DutyDesk>();
    services.AddScoped<TrialDesk>();
    services.AddScoped<CommissioningDesk>();
    services.AddScoped<IntegrationDesk>();
    services.AddScoped<SmartGrid.Web.Integrations.ExternalGate>();
    services.AddScoped<OperatorConsole>();
    services.AddSingleton(TrainingOptions.Read(builder.Configuration));
    services.AddSingleton(MapOptions.Read(builder.Configuration));
    services.AddSingleton(StuckLimits.Read(builder.Configuration));
    services.AddSingleton<TrainingHall>();
    services.AddScoped<TrainingDesk>();
    services.AddSingleton<ScadaService>();
    services.AddHttpClient(RegionLink.Client, c => c.Timeout = TimeSpan.FromSeconds(10))
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
    services.AddSingleton<WorkShare>();
    services.AddSingleton<RegionLink>();
    // Services stop in reverse order: the centre, the equipment and the clock first, then one last save.
    services.AddHostedService<GridPersistence>();
    services.AddHostedService<GridClock>();
    services.AddHostedService<TrialWatch>();
    // Tests look at it by hand, so that a warning never comes at a moment nobody expects.
    if (builder.Configuration["Escalation:Watch"] != "Off") services.AddHostedService<StuckWatch>();
    if (builder.Configuration["Contingency:Watch"] != "Off") services.AddHostedService<ContingencyWatch>();
    var messaging = MessagingOptions.Read(builder.Configuration);
    services.AddSingleton(messaging);
    services.AddSingleton<IMessageGateway, HttpMessageGateway>();
    services.AddSingleton<CustomerNotices>();
    services.AddScoped<Connections>();
    services.AddScoped<Flexibility>();
    services.AddScoped<CongestionDesk>();
    services.AddScoped<LoadSheddingDesk>();
    services.AddScoped<GisDesk>();
    services.AddScoped<FaultRecordingDesk>();
    services.AddScoped<IslandDesk>();
    services.AddSingleton<SensorHub>();
    services.AddScoped<SensorDesk>();
    services.AddScoped<FirstContactDesk>();
    services.AddScoped<IndicatorPlanning>();
    services.AddScoped<TransformerDesk>();
    if (builder.Configuration["Mqtt:Watch"] != "Off") services.AddHostedService<SensorWatch>();
    if (builder.Configuration["Recordings:Watch"] != "Off") services.AddHostedService<RecordingFetch>();
    if (builder.Configuration["Islands:Watch"] != "Off") services.AddHostedService<IslandWatch>();
    services.AddHostedService<FaultLearningWatch>();
    if (builder.Configuration["Mqtt:Watch"] != "Off") services.AddHostedService<SensorSimulator>();
    services.AddSingleton<GisWatch>();
    if (builder.Configuration["Gis:Watch"] != "Off") services.AddHostedService(s => s.GetRequiredService<GisWatch>());
    services.AddScoped<RiskDesk>();
    services.AddScoped<EnergyBalanceDesk>();
    services.AddScoped<StockDesk>();
    services.AddScoped<VoltageQualityDesk>();
    services.AddSingleton<MeterCheckCache>();
    services.AddSingleton<MisplacedMeterCache>();
    services.AddSingleton<UnseenLossCache>();
    services.AddScoped<CustomerHistoryDesk>();
    services.AddScoped<NearbyDesk>();
    services.AddSingleton<PhaseBalanceCache>();
    if (builder.Configuration["MeterCheck:Watch"] != "Off") services.AddHostedService<MeterCheckWatch>();
    if (builder.Configuration["History:Watch"] != "Off") services.AddHostedService<HistoryWatch>();
    if (builder.Configuration["Sky:Watch"] != "Off") services.AddHostedService<SkyWatch>();
    if (builder.Configuration["VoltVar:Watch"] != "Off") services.AddHostedService<VoltVarWatch>();
    if (builder.Configuration["Shedding:Watch"] != "Off") services.AddHostedService<ShedWatch>();
    if (builder.Configuration["VoltageQuality:Watch"] != "Off") services.AddHostedService<VoltageQualityWatch>();
    if (builder.Configuration["Partition:Watch"] != "Off") services.AddHostedService<PartitionWatch>();
    if (builder.Configuration["Energy:Watch"] != "Off") services.AddHostedService<EnergyWatch>();
    if (builder.Configuration["Congestion:Watch"] != "Off") services.AddHostedService<CongestionWatch>();
    services.AddScoped<MeterEnergyDesk>();
    services.AddSingleton<HostingCapacity>();
    services.AddScoped<CapacityDesk>();
    services.AddSingleton<PublicReportLimits>();
    services.AddScoped<PublicReports>();
    services.AddScoped<MeasurementHistory>();
    services.AddSingleton<ContingencyChecks>(); services.AddScoped<ContingencyDesk>();
    services.AddSingleton<SwitchPlacements>(); services.AddScoped<PlacementDesk>();
    services.AddSingleton<GrowthPlans>(); services.AddScoped<GrowthDesk>();
    services.AddScoped<MeterCheckDesk>();
    services.AddScoped<PhaseBalanceDesk>();
    services.AddScoped<StateEstimation>();
    if (messaging.Watch) services.AddHostedService<CustomerNoticeWatch>();
    services.AddHostedService(p => p.GetRequiredService<LoadForecaster>());
    services.AddHostedService(p => p.GetRequiredService<ScadaService>());
    services.AddHostedService(p => p.GetRequiredService<RegionLink>());
    services.AddHostedService(p => p.GetRequiredService<TrainingHall>());
}
services.AddSingleton<UpkeepService>();
services.AddHostedService(p => p.GetRequiredService<UpkeepService>());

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
var security = SecurityOptions.Read(builder.Configuration);
services.AddSingleton(security);
services.AddScoped<ClientAddress>();
services.AddSingleton<JournalSeal>();
if (security.Proxies.Count > 0)
    services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        foreach (var proxy in security.Proxies) o.KnownProxies.Add(proxy);
    });
services.AddScoped<UserAdministration>();

// A sign-in holds on the servers of one region, whose keys are in its database, and on no other server.
services.AddDataProtection().SetApplicationName("SmartGridDms" + node.Suffix);
services.AddSingleton<IConfigureOptions<KeyManagementOptions>>(p => new ConfigureOptions<KeyManagementOptions>(
    o => o.XmlRepository = new DatabaseKeyStore(p.GetRequiredService<IDbContextFactory<DmsDb>>())));
if (node.Suffix != "") services.AddAntiforgery(o => o.Cookie.Name = "SmartGridDms-af" + node.Suffix);
services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();
// Made first, so a second copy ends before it touches the database, and this one lets go of its file only after everything else.
app.Services.GetService<RunningInstance>();

BackupInfo? beforeUpdate = null;
async Task MigrateAsync(CancellationToken cancel)
{
    await using var scope = app.Services.CreateAsyncScope();
    var database = scope.ServiceProvider.GetRequiredService<DmsDb>().Database;
    // A new version of the program changes the database, which only a copy can undo.
    var backups = app.Services.GetRequiredService<Backups>();
    if (backups.Options.Folder is not null && (await database.GetAppliedMigrationsAsync(cancel)).Any() && (await database.GetPendingMigrationsAsync(cancel)).Any())
    {
        (beforeUpdate, var error) = await backups.RunAsync("Pre nove verzije", cancel);
        if (beforeUpdate is null) throw new InvalidOperationException($"The database was not updated, because its backup failed: {error}");
    }
    await database.MigrateAsync(cancel);
}
// With PostgreSQL two servers may share a region: one controls it, the other waits here until it may take over.
// Only the one in control changes the database, so a new version waiting as standby leaves the running one alone.
// A copy at another location cannot be changed at all before it becomes the main database.
var (lease, site) = (app.Services.GetService<ControlLease>(), app.Services.GetService<SecondSite>());
if (lease is null || !await lease.TableExistsAsync(CancellationToken.None) && (site is null || !(await site.ReadOwnAsync(CancellationToken.None)).Replica)) await MigrateAsync(app.Lifetime.ApplicationStopping);
if (lease is not null)
{
    var standby = new Standby(lease, app.Services.GetRequiredService<FailoverOptions>(), node.IsCenter ? " centra" : node.Name == "" ? "" : $" oblasti {node.Name}",
        app.Services.GetRequiredService<ILoggerFactory>().CreateLogger<Standby>(), site);
    await standby.WaitForControlAsync(builder.Configuration["urls"], app.Lifetime.ApplicationStopping, builder.Configuration.GetSection("Kestrel"), security.RequireHttps);
    app.Logger.LogInformation("This server controls the region, right number {Epoch}", lease.Epoch);
    await lease.HoldAsync(MigrateAsync, app.Lifetime.ApplicationStopping);
    if (standby.ApprovedBy is { } approvedBy) app.Services.GetRequiredService<IAuditLog>().Audit(approvedBy, L($"Odobreno preuzimanje upravljanja, server {lease.Name}"));
}
if (beforeUpdate is not null) app.Services.GetRequiredService<IAuditLog>().Audit(UpkeepService.Source, L($"Nova verzija baze. Kopija stare je {beforeUpdate.File}. {beforeUpdate.Check}"));
await LanguageDesk.ApplyAsync(app.Services, builder.Configuration[LanguageDesk.Setting]);
await TextCorrectionDesk.ApplyAsync(app.Services);
var upkeep = app.Services.GetRequiredService<UpkeepState>();
upkeep.Load();
if (upkeep.Restored is { } restored)
{
    app.Services.GetRequiredService<IAuditLog>().Audit(UpkeepService.Source, L($"{restored.Cause}, stanje od {Labels.Time(restored.TakenAt.ToLocalTime())}"));
    // Bans and permissions written after the copy are missing, so nobody may operate the equipment before people look.
    if (!node.IsCenter && app.Services.GetRequiredService<GridHost>().Current is { IsLive: true } engine) engine.SetControl(false, UpkeepService.Source);
}

if (security.Proxies.Count > 0) app.UseForwardedHeaders();
app.Use((context, next) => app.Services.GetRequiredService<Transport>().EnforceAsync(context, next));
if (security.RequireHttps) app.UseCookiePolicy(new() { Secure = CookieSecurePolicy.Always });

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

// One language for the whole installation, whatever the browser asks for.
app.Use((context, next) =>
{
    // The culture of the language with its plain signs for numbers: the middleware of ASP.NET would make it anew from the name.
    (System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture) = (Lang.Culture, Lang.Culture);
    return next(context);
});
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseAuthentication();
// A crew has only its own orders. The connection through which the other screens work is closed to it as well.
app.Use((context, next) =>
{
    if (!context.User.IsInRole(Roles.Crew) || FieldApi.IsOpenToCrews(context.Request.Path)
        || context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null) return next(context);
    context.Response.Redirect(FieldApi.Root);
    return Task.CompletedTask;
});
app.UseAuthorization();
// Files and other plain requests ask the same AccessGuard as the screens, which reads the user from here.
app.Use((context, next) =>
{
    if (context.RequestServices.GetRequiredService<AuthenticationStateProvider>() is IHostEnvironmentAuthenticationStateProvider state)
        state.SetAuthenticationState(Task.FromResult(new AuthenticationState(context.User)));
    return next(context);
});
// A password handed out by an administrator opens nothing except the page where it is changed,
// and a role that signs in with a code opens nothing until the code has been set up.
app.Use((context, next) =>
{
    context.RequestServices.GetRequiredService<ClientAddress>().Value = context.Connection.RemoteIpAddress;
    var open = context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null || context.Request.Path.StartsWithSegments("/nalog");
    var target = context.User.HasClaim(c => c.Type == DmsClaims.MustChangePassword) ? "/nalog/lozinka"
        : context.User.HasClaim(c => c.Type == DmsClaims.MustSetUpTwoFactor) ? "/nalog/dvostruka-prijava" : null;
    if (target is null || open) return next(context);
    context.Response.Redirect(target);
    return Task.CompletedTask;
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
    var foreign = node.IsCenter
        ? page?.Namespace == typeof(FieldOrdersPage).Namespace || page?.Namespace == typeof(Home).Namespace && page != typeof(NotFound) && page != typeof(Error)
        : page?.Namespace == typeof(CenterPage).Namespace;
    if (!foreign) return next(context);
    context.Response.StatusCode = StatusCodes.Status404NotFound;
    return Task.CompletedTask;
});
app.UseAntiforgery();

app.MapStaticAssets().AllowAnonymous();
app.MapPost("/nalog/odjava", async (SignInManager<DmsUser> signIn, IAuditLog host, HttpContext context, [FromForm] string? _) =>
{
    if (context.User.Identity?.Name is { } name) host.Audit(name, L("Odjava"));
    await signIn.SignOutAsync();
    return Results.LocalRedirect("/nalog/prijava");
});
if (node.IsCenter)
{
    app.MapPost(Exchange.Path, (HttpRequest request, RegionReport report, CenterExchange exchange, CancellationToken cancel) =>
        exchange.ReceiveAsync(request.Headers[Exchange.CodeHeader], request.Headers[Exchange.KeyHeader], report, cancel))
        .AllowAnonymous().WithMetadata(new SkipStatusCodePagesAttribute()); // a region has to see why it was refused
    app.MapGet("/centar/prekidi/izvestaj.xlsx", async (DateOnly od, [FromQuery(Name = "do")] DateOnly until, CenterWork work) =>
        until < od || until.Year > 9000 ? Results.BadRequest() : Results.File(CenterWork.Export(await work.ReliabilityAsync(od, until)),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", L($"Prekidi svih oblasti {od:yyyy-MM-dd} do {until:yyyy-MM-dd}.xlsx")))
        .RequireAuthorization();
}
else
{
    MapFiles(app);
    ExternalApi.Map(app);
    FieldApi.Map(app);
}

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();

static void MapFiles(WebApplication app)
{
    // Excel files: the sample shows how to fill one in, the active network can be corrected and imported again.
    var administrators = new AuthorizeAttribute { Roles = Roles.Administrator };
    app.MapGet("/uvoz/primer.xlsx", () => Workbook(SampleGrid.Create(), L("Primer mreže"))).RequireAuthorization(administrators);
    app.MapGet("/uvoz/primer-napajanje.xlsx", () => Workbook(SampleGrid.CreateWithSupply(), L("Primer mreže sa napajanjem"))).RequireAuthorization(administrators);
    app.MapGet("/uvoz/primer-elektrane.xlsx", () => Workbook(SampleGrid.CreateWithPlants(), L("Primer mreže sa elektranama"))).RequireAuthorization(administrators);
    app.MapGet("/uvoz/primer-zastita.xlsx", () => Workbook(SampleGrid.CreateWithProtection(), L("Primer mreže sa zaštitom"))).RequireAuthorization(administrators);
    app.MapGet("/uvoz/aktivna.xlsx", (GridHost host) => Workbook(host.World.Network, host.World.Network.Name)).RequireAuthorization(administrators);
    app.MapGet("/uvoz/aktivna-cim.zip", (GridHost host) => Cim(host.World.Network, host.World.Network.Name)).RequireAuthorization(administrators);
    // What was read from a CIM file, to be completed by hand and imported again.
    app.MapGet("/uvoz/dopuna/{id:guid}.xlsx", (Guid id, HttpContext context, Drafts<NetworkFile> drafts) => drafts.Find(id, context.User.Identity?.Name) is { } rows
        ? File(ExcelNetwork.Export(rows), L($"{rows.Name} - za dopunu")) : Results.NotFound(L("Datoteka više nije spremna. Pročitaj CIM ponovo."))).RequireAuthorization(administrators);
    // Everything a utility has to prepare, and what is wrong with what it has prepared.
    var forms = new Lazy<byte[]>(DataForms.Zip);
    app.MapGet("/priprema/obrasci.zip", () => Results.File(forms.Value, "application/zip", L("Obrasci za probu.zip"))).RequireAuthorization(administrators);
    app.MapGet("/priprema/izvestaj/{id:guid}.docx", (Guid id, HttpContext context, Drafts<DataReport> reports) => reports.Find(id, context.User.Identity?.Name) is { } report
        ? Results.File(DataReportFiles.Word(report), "application/vnd.openxmlformats-officedocument.wordprocessingml.document", $"{DataCommands.ReportName} {report.At:yyyy-MM-dd}.docx")
        : Results.NotFound(L("Izveštaj više nije spreman. Proveri podatke ponovo."))).RequireAuthorization(administrators);
    app.MapGet("/priprema/izvestaj/{id:guid}.xlsx", (Guid id, HttpContext context, Drafts<DataReport> reports) => reports.Find(id, context.User.Identity?.Name) is { } report
        ? File(DataReportFiles.Excel(report), $"{DataCommands.ReportName} {report.At:yyyy-MM-dd}") : Results.NotFound(L("Izveštaj više nije spreman. Proveri podatke ponovo."))).RequireAuthorization(administrators);
    // Only a file. The network changes when it is imported and somebody else approves it.
    app.MapGet("/opterecenje/uklopno-stanje.xlsx", (GridHost host, string[] ukljuci, string[] iskljuci) => LossStudy.Apply(host.World.Network, ukljuci, iskljuci) is { } changed
        ? Workbook(changed, L($"{host.World.Network.Name} - predlog uklopnog stanja")) : Results.BadRequest()).RequireAuthorization(administrators);
    var operators = new AuthorizeAttribute { Roles = string.Join(',', Roles.Operators) };
    app.MapGet("/uvoz/{id:int}/mreza.xlsx", async (int id, NetworkAdministration networks) => await networks.ModelAsync(id) is { } model
        ? Workbook(model, L($"{model.Name} - verzija {id}")) : Results.NotFound()).RequireAuthorization(operators);
    app.MapGet("/uvoz/{id:int}/mreza-cim.zip", async (int id, NetworkAdministration networks) => await networks.ModelAsync(id) is { } model
        ? Cim(model, L($"{model.Name} - verzija {id}")) : Results.NotFound()).RequireAuthorization(operators);
    app.MapGet("/uvoz/{id:int}/izmene.xlsx", async (int id, NetworkAdministration networks) => await networks.ReviewAsync(id) is { } review
        ? File(NetworkReport.Export(review), L($"Izmene mreže - verzija {id}")) : Results.NotFound()).RequireAuthorization(operators);
    app.MapGet("/scada/predlog.xlsx", (GridHost host) => File(ExcelSignals.Export(ScadaConfig.Propose(host.World.Network)), L("Signali - predlog"))).RequireAuthorization(administrators);
    app.MapGet("/pustanje/zapisnik.xlsx", async (CommissioningDesk desk) => await desk.ReportAsync() is { } report
        ? File(report, L($"Puštanje u rad {DateTime.Now:yyyy-MM-dd}")) : Results.NotFound());
    app.MapGet("/veze/podrucja.xlsx", async (IntegrationDesk desk) => await desk.AreasFileAsync() is { } file
        ? File(file, L($"Područja stanica {DateTime.Now:yyyy-MM-dd}")) : Results.NotFound()).RequireAuthorization(administrators);
    app.MapGet("/veze/merna-mesta.xlsx", async (IntegrationDesk desk) => await desk.PointsFileAsync() is { } file
        ? File(file, L($"Merna mesta {DateTime.Now:yyyy-MM-dd}")) : Results.NotFound()).RequireAuthorization(administrators);
    app.MapGet("/probni-rad/izvestaj.xlsx", async (TrialDesk desk) => await desk.ReportAsync() is { } report
        ? File(report, L($"Probni rad {DateTime.Now:yyyy-MM-dd}")) : Results.NotFound());
    app.MapGet("/probni-rad/stanje.xlsx", (GridHost host) =>
    {
        var engine = host.Current;
        return File(ExternalStateFile.Export(engine.Model, engine.Snapshot.AllClosed, DateTime.Now), L($"Stanje {DateTime.Now:yyyy-MM-dd HHmm}"));
    });
    app.MapGet("/scada/prva-veza/{connection}.xlsx", async (string connection, DmsDb db) => GridStore.ReadSignals(await db.Scada.AsNoTracking().FirstOrDefaultAsync()) is { } signals
        && FirstContactDesk.ProposedFile(signals, connection) is { } file ? File(file, L($"Signali - dopuna {connection}")) : Results.NotFound()).RequireAuthorization(administrators);
    app.MapFieldTexts();
    app.MapGet("/odrzavanje/tekstovi/{code}.xlsx", async (string code, TextCorrectionDesk desk) => await desk.ExportAsync(code) is { } file
        ? File(file, L($"Tekstovi sistema {code} {DateTime.Now:yyyy-MM-dd}")) : Results.NotFound()).RequireAuthorization(administrators);
    app.MapGet("/oprema/transformatori.xlsx", async (TransformerDesk desk) => await desk.ExportAsync() is { } file
        ? File(file, L($"Podaci transformatora {DateTime.Now:yyyy-MM-dd}")) : Results.NotFound());
    app.MapGet("/scada/spisak.xlsx", async (DmsDb db) => GridStore.ReadSignals(await db.Scada.AsNoTracking().FirstOrDefaultAsync()) is { } signals
        ? File(ExcelSignals.Export(signals), L("Signali")) : Results.NotFound()).RequireAuthorization(administrators);
    app.MapGet("/prekidi/{id:int}/izvestaj.docx", async (int id, GridHost host, OutageReports reports, HttpContext context) =>
        await reports.StatementAsync(host.Current, host.World.Mode, id, context.User.Identity?.Name ?? "") is { } statement
            ? Results.File(statement.Word(), "application/vnd.openxmlformats-officedocument.wordprocessingml.document", statement.FileName)
            : Results.NotFound());
    app.MapGet("/oprema/ulaganja.{format:regex(^(xlsx|docx)$)}", async (string format, GridHost host, AssetReports assets, OutageReports outages, ContingencyChecks checks) =>
    {
        var plan = await InvestmentPlan.CreateAsync(host.Current, assets, outages, host.World.Mode, checks.Fresh(host.Current));
        return format == "xlsx"
            ? Results.File(plan.Excel(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", plan.FileName("xlsx"))
            : Results.File(plan.Word(), "application/vnd.openxmlformats-officedocument.wordprocessingml.document", plan.FileName("docx"));
    });
    app.MapGet("/napon/kvalitet.{format:regex(^(xlsx|docx)$)}", async (string format, [FromQuery(Name = "nedelja")] string? week,
        GridHost host, IDbContextFactory<DmsDb> factory) =>
    {
        if (!DateOnly.TryParseExact(week, "yyyy-MM-dd", out var w)) return Results.BadRequest();
        await using var db = await factory.CreateDbContextAsync();
        var engine = host.Current;
        var view = await VoltageQuality.ViewAsync(db, engine, w);
        var name = L($"Kvalitet napona {w:yyyy-MM-dd}.{format}");
        return format == "xlsx"
            ? Results.File(VoltageQuality.Excel(view, engine.Model, host.World.Network.Name), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", name)
            : Results.File(VoltageQuality.Word(view, engine.Model, host.World.Network.Name), "application/vnd.openxmlformats-officedocument.wordprocessingml.document", name);
    });
    app.MapGet("/gubici/mesecno.{format:regex(^(xlsx|docx)$)}", async (string format, [FromQuery(Name = "mesec")] string? month, [FromQuery(Name = "ostalo")] double? other,
        GridHost host, IDbContextFactory<DmsDb> factory) =>
    {
        if (!DateTime.TryParseExact(month, "yyyy-MM", null, System.Globalization.DateTimeStyles.None, out var m) || other is < 0 or > 30) return Results.BadRequest();
        await using var db = await factory.CreateDbContextAsync();
        var view = await EnergyBalance.ViewAsync(db, host.Current, m, other ?? EnergyBalance.OtherPercent);
        var name = L($"Gubici {m:yyyy-MM}.{format}");
        return format == "xlsx"
            ? Results.File(EnergyBalance.Excel(view, host.World.Network.Name), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", name)
            : Results.File(EnergyBalance.Word(view, host.World.Network.Name), "application/vnd.openxmlformats-officedocument.wordprocessingml.document", name);
    });
    app.MapGet("/radovi/{id:int}/najava.docx", async (int id, WorkOrders orders) => await orders.NoticeAsync(id) is { } notice
        ? Results.File(notice.Word(), "application/vnd.openxmlformats-officedocument.wordprocessingml.document", notice.FileName)
        : Results.NotFound());
    app.MapGet("/izvestaj.docx", async ([FromQuery(Name = "od")] string from, [FromQuery(Name = "do")] string until, GridHost host, OutageReports reports,
        IDbContextFactory<DmsDb> factory, HttpContext context) =>
    {
        if (SmartGrid.Web.Components.Pages.DailyReportPage.Parse(from) is not { } od || SmartGrid.Web.Components.Pages.DailyReportPage.Parse(until) is not { } to
            || SmartGrid.Web.Components.Pages.DailyReportPage.DailyReportCheck(od, to) is not null) return Results.BadRequest();
        var report = await DailyReport.CreateAsync(host.Current, host.World.Mode, factory, reports, context.User.Identity?.Name ?? "", od, to);
        return Results.File(report.Word(), "application/vnd.openxmlformats-officedocument.wordprocessingml.document", report.FileName);
    });
    app.MapGet("/prekidi/pouzdanost.docx", async (DateOnly od, [FromQuery(Name = "do")] DateOnly until, GridHost host, OutageReports reports, HttpContext context) =>
    {
        if (until < od || until.Year > 9000 || until.DayNumber - od.DayNumber > ReliabilityStatement.MaxDays) return Results.BadRequest();
        var statement = await reports.PeriodStatementAsync(host.Current, host.World.Mode, od.ToDateTime(default), until.AddDays(1).ToDateTime(default), context.User.Identity?.Name ?? "");
        return Results.File(statement.Word(), "application/vnd.openxmlformats-officedocument.wordprocessingml.document", statement.FileName);
    });
    app.MapGet("/prekidi/izvestaj.xlsx", async (DateOnly od, [FromQuery(Name = "do")] DateOnly until, GridHost host, OutageReports reports) =>
    {
        if (until < od || until.Year > 9000) return Results.BadRequest();
        var (engine, mode) = (host.Current, host.World.Mode);
        var report = await reports.ComputeAsync(engine.Scope, engine.Model.TotalCustomers, od.ToDateTime(default), until.AddDays(1).ToDateTime(default), engine.Snapshot.Time);
        return File(OutageReports.Export(report, SampleGrid.Shown(engine.Model.Name), ScadaAdministration.Name(mode)), L($"Prekidi {od:yyyy-MM-dd} do {until:yyyy-MM-dd}"));
    });
    app.MapGet("/elektrane/ogranicenja.xlsx", async (DateOnly od, [FromQuery(Name = "do")] DateOnly until, GridHost host, PlantReports reports) =>
    {
        if (until < od || until.Year > 9000) return Results.BadRequest();
        var (engine, mode, from, to) = (host.Current, host.World.Mode, od.ToDateTime(default), until.AddDays(1).ToDateTime(default));
        var rows = await reports.LimitsAsync(engine.Scope, from, to, engine.Snapshot);
        return File(PlantReports.Export(rows, from, to, engine.Snapshot.Time, SampleGrid.Shown(engine.Model.Name), ScadaAdministration.Name(mode)), L($"Ograničenja elektrana {od:yyyy-MM-dd} do {until:yyyy-MM-dd}"));
    });
    app.MapGet("/modeli/skup.jsonl", async (ModelDesk desk) => await desk.ExportAsync() is { } lines ? Results.File(System.Text.Encoding.UTF8.GetBytes(lines), "application/x-ndjson", L($"Obučavajući skup {DateTime.Now:yyyy-MM-dd}.jsonl")) : Results.Forbid()).RequireAuthorization(administrators);
    app.MapGet("/prognoza/merenja.xlsx", async (ForecastDesk desk) => File(await desk.ExportAsync(), L($"Merenja potrošnje {DateTime.Now:yyyy-MM-dd}"))).RequireAuthorization(administrators);
    app.MapGet("/oprema/spisak.xlsx", async (GridHost host, AssetReports reports) =>
    {
        var (engine, mode) = (host.Current, host.World.Mode);
        var book = await reports.ReadAsync(engine);
        return File(AssetReports.Export(book, SampleGrid.Shown(engine.Model.Name), ScadaAdministration.Name(mode)), L($"Oprema {book.Today:yyyy-MM-dd}"));
    });
    static IResult Workbook(GridModel model, string name) => File(ExcelNetwork.Export(model), name);
    static IResult Cim(GridModel model, string name) => Results.File(CimWriter.Export(model, DateTime.UtcNow), "application/zip", L($"{name} - CIM.zip"));
    static IResult File(byte[] workbook, string name) => Results.File(workbook,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"{name}.xlsx");
}

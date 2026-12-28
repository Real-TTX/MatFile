using System.Text.Encodings.Web;
using System.Text.Unicode;
using System.Threading.RateLimiting;
using MatFile.Web;
using MatFile.Web.Api;
using MatFile.Web.Data;
using MatFile.Web.Platform;
using MatFile.Web.Security;
using MatFile.Web.Services;
using MatFile.Web.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.WebEncoders;
using MatPlatform;

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddEnvironmentVariables();

var paths = MatFilePaths.Create(builder.Configuration, builder.Environment);
var configStore = new MatFileConfigStore(paths);
var settings = configStore.Settings;

builder.Services.AddSingleton(paths);
builder.Services.AddSingleton(configStore);
builder.Services.AddSingleton<AppInfo>();
builder.Services.AddSingleton<UiSprite>();
builder.Services.AddSingleton<PasswordHasher>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<ICurrentUser, HttpCurrentUser>();
builder.Services.AddSingleton<AuditInterceptor>();

builder.Services.AddDbContext<MatFileDbContext>((serviceProvider, options) =>
    options.UseSqlite(paths.ConnectionString)
           .AddInterceptors(serviceProvider.GetRequiredService<AuditInterceptor>()));

builder.Services.AddScoped<DeviceRevocation>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<UserService>();
builder.Services.AddScoped<RoleService>();
builder.Services.AddScoped<StorageRootService>();
builder.Services.AddScoped<ExplorerStateService>();
builder.Services.AddScoped<FileOperationService>();
builder.Services.AddScoped<ActivityLogService>();
builder.Services.AddSingleton<UploadLocks>();
builder.Services.AddSingleton<FileWriter>();
builder.Services.AddSingleton<FolderLists>();
builder.Services.AddScoped<UploadService>();
builder.Services.AddHostedService<UploadSweeper>();
builder.Services.AddScoped<AppFiles>();
builder.Services.AddSingleton<JobService>();
builder.Services.AddHostedService<JobRunner>();
builder.Services.AddSingleton<SearchService>();
builder.Services.AddScoped<SystemStatusService>();
builder.Services.AddScoped<CloudBridgeService>();
builder.Services.AddSingleton<StorageSurveyCache>();
// Offene Verbindungen zu SFTP und FTP wiederverwenden - das Anmelden kostet
// bei SSH mehrere hundert Millisekunden je Anfrage.
builder.Services.AddSingleton(_ => new ConnectionPool<Renci.SshNet.SftpClient>(
    client => client.IsConnected, client => client.Dispose()));
builder.Services.AddSingleton(_ => new ConnectionPool<FluentFTP.AsyncFtpClient>(
    client => client.IsConnected, client => client.Dispose()));
builder.Services.AddHostedService<ConnectionPoolSweeper>();

builder.Services.AddSingleton<StorageProviderFactory>();
builder.Services.AddSingleton<SecretProtector>();

builder.Services.AddHttpClient(StorageProviderFactory.WebDavClient, client =>
{
    // Diese Grenze gälte auch für den Inhalt: eine große Datei käme nie an. Der Provider begrenzt jede Anfrage selbst.
    client.Timeout = Timeout.InfiniteTimeSpan;
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    ConnectTimeout = TimeSpan.FromSeconds(15),
    // Umleitungen behandelt der Provider selbst - beim automatischen Folgen
    // verwirft HttpClient den Authorization-Header.
    AllowAutoRedirect = false
});

// Der Plattformvertrag der Mat-Apps (MatDesign docs/PLATFORM.md): /api, /api/health, /api/state, /api/configure, /api/actions
// aus dem Paket MatPlatform (eine Kopie in MatPlatform/); MatFilePlatform beschreibt MatFile und liefert die Werte.
// MAT_API_KEY schützt den Teil mit Werten, MATIDENTITY_* schaltet die Anmeldung über MatIdentity ein (ohne: alles wie bisher).
var platform = builder.AddMatPlatform<MatFilePlatform>(MatFilePlatform.Describe);

// Schlüssel im Volume -> Cookies und damit Sitzungen überleben einen Container-Neustart.
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(paths.KeyDirectory))
    .SetApplicationName("MatFile");

builder.Services.AddAuthentication(MatFileClaims.AuthenticationScheme)
    .AddCookie(MatFileClaims.AuthenticationScheme, options =>
    {
        options.Cookie.Name = "matfile.session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = settings.RequireSecureCookie
            ? CookieSecurePolicy.Always
            : CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/Login";
        options.LogoutPath = "/Logout";
        options.AccessDeniedPath = "/Error";
        options.ReturnUrlParameter = "returnUrl";
        options.ExpireTimeSpan = TimeSpan.FromDays(settings.SessionLifetimeDays);
        options.SlidingExpiration = true;
        options.Events.OnValidatePrincipal = AuthService.ValidatePrincipalAsync;
        // Ein fehlendes Recht ist überall ein 403; bei Seiten zeigt die Fehlerseite den Text dazu.
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };

        options.Events.OnRedirectToLogin = context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }

            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
    })
    // Anmeldung über MatIdentity, nur mit MATIDENTITY_AUTHORITY (ohne ändert sich nichts).
    // Ein abgelehntes Konto (deaktiviert, mehrdeutig) landet mit einer Meldung auf der lokalen Anmeldung.
    .AddMatIdentitySignIn<MatFileIdentityUsers>(platform, options =>
    {
        options.CookieScheme = MatFileClaims.AuthenticationScheme;
        options.LoginPath = "/Login";
        options.AccessDeniedPath = "/Login?local=1&denied=1";
    })
    // Geräte (die iPhone-App) melden sich über den Browser an und bekommen einen eigenen Schlüssel; er gilt nur unter /api/apps.
    .AddMatDeviceSignIn<DeviceStore>(options =>
    {
        options.AppName = "MatFile";
        options.PagePath = "/Account/Devices";
        options.Clients["matdrive-ios"] = "MatDrive (iOS)";
        options.PublicUrl = http => CloudBridgeService.PublicAddress(platform.AppPublicUrl, http.RequestServices.GetRequiredService<MatCloudBridge>().Current);
    });

// Verwaltung › MatCloud: die Verbindung mit einem Konto dort (/data/matplatform/matcloud.json) und die Brücke, über die MatFile von außen
// erreichbar ist (MatDesign docs/BRIDGE.md). Es passiert nichts, bevor ein Administrator beides einschaltet.
builder.Services.AddMatCloudConnection(options =>
{
    options.App = MatFilePlatform.AppId;
    options.AppName = AppInfo.ProductName;
    options.AppVersion = AppInfo.CurrentVersion;
    options.DataDirectory = paths.DataDirectory;
    options.PublicUrl = platform.AppPublicUrl;
});
builder.Services.AddMatCloudBridge(options =>
    options.Problem = (services, cancellationToken) => services.GetRequiredService<CloudBridgeService>().FindProblemAsync(cancellationToken));

builder.Services.AddAuthorizationBuilder()
    .AddMatFilePolicies()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

// Oberflächensprachen: Englisch ist Standard, Deutsch ist über die Sprachauswahl wählbar.
builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");

builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    options.SetDefaultCulture(MatFileCultures.Default);
    options.AddSupportedCultures(MatFileCultures.Codes);
    options.AddSupportedUICultures(MatFileCultures.Codes);
    options.ApplyCurrentCultureToResponseHeaders = true;
});

// Umlaute und Sonderzeichen nicht als HTML-Entities ausgeben.
builder.Services.Configure<WebEncoderOptions>(options =>
    options.TextEncoderSettings = new TextEncoderSettings(UnicodeRanges.All));

builder.Services.AddRazorPages(options =>
{
    options.Conventions.AllowAnonymousToPage("/Login");
    options.Conventions.AllowAnonymousToPage("/Setup");
    options.Conventions.AllowAnonymousToPage("/Error");
    options.Conventions.AllowAnonymousToPage("/SetLanguage");
    // Die Verwaltung: jeder Bereich braucht sein eigenes Recht (dasselbe wie an den Endpunkten unter /api).
    options.Conventions.AuthorizeFolder("/Admin/Users", MatFilePolicies.ManageUsers);
    options.Conventions.AuthorizeFolder("/Admin/Roles", MatFilePolicies.ManageRoles);
    options.Conventions.AuthorizeFolder("/Admin/Locations", MatFilePolicies.ManageRoots);
    options.Conventions.AuthorizePage("/Admin/Activity", MatFilePolicies.ViewActivityLog);
    options.Conventions.AuthorizePage("/Admin/MatCloud", MatFilePolicies.ManageSettings);
    options.Conventions.AuthorizePage("/Admin/System", MatFilePolicies.ManageSettings);
    // Dateien gehen nie über eine Seite: ein Formular ist klein. Ohne Grenze belegte jeder ohne Anmeldung 30 MB Arbeitsspeicher je Anfrage.
    options.Conventions.ConfigureFilter(new RequestSizeLimitAttribute(256 * 1024));
})
.AddViewLocalization()
.AddDataAnnotationsLocalization(options =>
    options.DataAnnotationLocalizerProvider = (_, factory) => factory.Create(typeof(SharedResource)))
.AddMvcOptions(options =>
{
    // Nicht jedes Non-Nullable-Feld ist ein Pflichtfeld - sonst entstehen zudem
    // unübersetzte Meldungen. Pflichtfelder werden ausdrücklich mit [Required] markiert.
    options.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true;
});

// Anmeldeversuche begrenzen: die Kontosperre schützt ein Konto, das hier bremst den
// Absender - also auch das Durchprobieren vieler verschiedener Benutzernamen.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        if (!HttpMethods.IsPost(context.Request.Method) || !IsLoginPath(context.Request.Path))
        {
            return RateLimitPartition.GetNoLimiter("frei");
        }

        return RateLimitPartition.GetFixedWindowLimiter(ClientKey(context), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Clamp(settings.LoginAttemptsPerMinute, 3, 1000),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });
    });

    options.OnRejected = async (context, _) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "60";

        // Eine App bekommt auch hier ihren Satz als JSON.
        if (context.HttpContext.Request.Path.StartsWithSegments("/api/apps"))
        {
            await AppEndpoints.TooManyRequestsAsync(context.HttpContext);
        }
    };
});

static bool IsLoginPath(PathString path)
    => path.StartsWithSegments("/Login") || path.StartsWithSegments("/Setup") || path.StartsWithSegments("/Account/ChangePassword");

// Hinter einem Reverse-Proxy steht die echte Adresse in X-Forwarded-For; darum kümmert
// sich UseForwardedHeaders, das vor dem Limiter läuft. Bei IPv6 zählt das /64: so viele Adressen hat ein einziger Anschluss.
static string ClientKey(HttpContext context)
    => MatDeviceRequests.Neighbours(context.Connection.RemoteIpAddress?.ToString());

// MatFile läuft typischerweise hinter einem Reverse-Proxy des NAS.
var proxies = TrustedProxies.Parse(builder.Configuration[TrustedProxies.Variable]);
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    proxies.ApplyTo(options);
});

var app = builder.Build();

app.UseForwardedHeaders();

if (proxies.Unreadable.Count > 0)
{
    app.Logger.LogWarning("{Variable}: weder Adresse noch Netz: {Entries}", TrustedProxies.Variable, string.Join(", ", proxies.Unreadable));
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
}

app.UseStatusCodePagesWithReExecute("/Error", "?code={0}");
app.UseRouting();
// Vor der Bremse: auch wer abgewiesen wird, bekommt den Satz in seiner Sprache.
app.UseRequestLocalization();
// Nach UseRouting: die Grenze der anonymen Plattform-Endpunkte (/api, /api/health) hängt am Endpunkt.
app.UseRateLimiter();
app.UseAuthentication();
app.UseOwnPagesOnly();
app.UseAuthorization();

// Erzwungener Kennwortwechsel (erste Anmeldung oder Zurücksetzen durch einen Administrator).
app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true && context.User.RequiresPasswordChange())
    {
        var path = context.Request.Path.Value ?? string.Empty;
        var allowed = path.StartsWith("/Account/ChangePassword", StringComparison.OrdinalIgnoreCase)
                      || path.StartsWith("/Logout", StringComparison.OrdinalIgnoreCase)
                      || path.StartsWith("/Login", StringComparison.OrdinalIgnoreCase)
                      || path.StartsWith(MatIdentitySignIn.CallbackPath, StringComparison.OrdinalIgnoreCase)
                      || path.StartsWith(MatIdentitySignIn.SignedOutCallbackPath, StringComparison.OrdinalIgnoreCase)
                      || path.StartsWith("/SetLanguage", StringComparison.OrdinalIgnoreCase)
                      || path.StartsWith("/css", StringComparison.OrdinalIgnoreCase)
                      || path.StartsWith("/js", StringComparison.OrdinalIgnoreCase)
                      || path.StartsWith("/icons", StringComparison.OrdinalIgnoreCase)
                      || path.StartsWith("/_content", StringComparison.OrdinalIgnoreCase)
                      || path.StartsWith("/favicon.ico", StringComparison.OrdinalIgnoreCase)
                      || path.StartsWith("/healthz", StringComparison.OrdinalIgnoreCase)
                      || path.StartsWith("/site.webmanifest", StringComparison.OrdinalIgnoreCase);

        if (!allowed)
        {
            context.Response.Redirect("/Account/ChangePassword");
            return;
        }
    }

    await next();
});

app.MapStaticAssets().AllowAnonymous();
app.MapRazorPages().WithStaticAssets();
app.MapFileSystemEndpoints();
app.MapFileOperationEndpoints();
app.MapPreviewEndpoints();
app.MapExplorerEndpoints();
app.MapRootManagementEndpoints();
app.MapSearchEndpoints();
app.MapAdminEndpoints();
app.MapSystemEndpoints();
app.MapActivityEndpoints();
// Neben MatFiles eigener API unter /api/...: keine Route überschneidet sich (/api/fs, /api/jobs, /api/settings, ... gegen
// /api, /api/health, /api/state, /api/configure, /api/actions).
app.MapMatPlatform();
// Für Apps auf anderen Geräten: die Anmeldung eines Geräts und die feste Schnittstelle zu den Dateien.
app.MapMatDeviceSignIn();
app.MapAppEndpoints();

app.MapGet("/healthz", (AppInfo info, MatFilePaths matFilePaths, MatFileDbContext db) =>
{
    var writable = matFilePaths.CanWrite();
    var databaseReady = db.Database.CanConnect();
    var healthy = writable && databaseReady;

    var payload = new
    {
        status = healthy ? "healthy" : "degraded",
        version = info.Version,
        channel = info.Channel,
        dataDirectory = matFilePaths.DataDirectory,
        dataWritable = writable,
        databaseReady,
        startedAt = info.StartedAt
    };

    return healthy ? Results.Ok(payload) : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
}).AllowAnonymous();

var appInfo = app.Services.GetRequiredService<AppInfo>();
app.Logger.LogInformation("MatFile {Version} ({Channel}) startet - Datenverzeichnis: {DataDirectory}",
    appInfo.Version, appInfo.Channel, paths.DataDirectory);

await DbSeeder.SeedAsync(app.Services, app.Logger);

app.Run();

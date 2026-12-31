using Wondarr.Api.Authentication;
using Wondarr.Api.Extensions;
using Wondarr.Api.Frontend;
using Wondarr.Api.Middleware;
using Wondarr.Api.Requests;
using Wondarr.Api.SignalR;
using Wondarr.Api.YouTube;
using Wondarr.Core;
using Wondarr.Core.Backup;
using Wondarr.Core.Configuration;
using Wondarr.Core.Domain;
using Wondarr.Core.Logging;
using Wondarr.Core.Metadata;
using Wondarr.Sources.Slskd;
using Wondarr.Sources.Torznab;
using Wondarr.Sources.YouTube;
using Microsoft.Extensions.Options;
using Scalar.AspNetCore;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

var environment = Environment.GetEnvironmentVariables();
var paths = WondarrPaths.Resolve(builder.Configuration, environment);

// A restore staged through the API is applied before the database is opened and before the config
// file is touched, so this start runs entirely against the restored files.
var restoreApplied = PendingRestore.ApplyIfStaged(paths, out var restoreMessage);

// Installs from before the rename (0.0.1-alpha.1) keep their data: compilarr.db becomes wondarr.db.
var adoptedLegacyDatabase = paths.AdoptLegacyDatabase();

// First run writes config.yml (with a generated API key) before anything reads the settings.
ConfigFileInitializer.EnsureInitialized(paths, builder.Configuration);
builder.Configuration.AddWondarrConfiguration(paths, environment);

builder.Services.AddWondarrConfiguration(builder.Configuration, paths);
builder.Services.AddWondarrPersistence($"Data Source={paths.DatabaseFile}");
builder.Services.AddWondarrCore();
builder.Services.AddWondarrMetadata(builder.Configuration);
builder.Services.AddWondarrApi(paths);
builder.Services.AddWondarrFrontend();
builder.Services.AddWondarrSlskd(builder.Configuration);
builder.Services.AddWondarrYouTube();
builder.Services.AddWondarrYouTubeSettings(builder.Configuration);
builder.Services.AddWondarrTorznab();

// Docker stops a container after 10 s by default and s6-overlay needs its own share of that (see
// docker/Dockerfile), so the host gets 8 s: slskd's SIGTERM wait and an import in flight must fit in it.
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(8));

// Serilog swallows its own sink failures unless told otherwise; send them to stderr (docker logs).
// SelfLog messages are Serilog's own and carry no event data, only exceptions and file paths.
Serilog.Debugging.SelfLog.Enable(message => Console.Error.WriteLine("serilog: " + message.TrimEnd()));

// Every sink is behind the secret registry, so nothing logged can leak the API key.
builder.Host.UseSerilog((_, services, loggerConfiguration) => LoggingSetup.Configure(
    loggerConfiguration,
    services.GetRequiredService<IOptions<LogOptions>>().Value,
    paths,
    services.GetRequiredService<ISecretRegistry>()),
    // Keep the process-wide Log.Logger untouched: several hosts (tests) can share one process.
    preserveStaticLogger: true);

var configured = builder.Configuration.GetSection("Server").Get<ServerOptions>() ?? new ServerOptions();
var bindAddress = string.IsNullOrWhiteSpace(configured.BindAddress) ? "*" : configured.BindAddress;
builder.WebHost.UseUrls($"http://{bindAddress}:{configured.Port}");

// A browser's domain ticket lists every group its owner is in, and all of it is one header.
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestHeadersTotalSize = 64 * 1024);

var app = builder.Build();

if (adoptedLegacyDatabase)
{
    ProgramLog.AdoptedLegacyDatabase(app.Logger, paths.LegacyDatabaseFile, paths.DatabaseFile);
}

if (restoreApplied)
{
    ProgramLog.RestoreApplied(app.Logger, restoreMessage!);
}
else if (restoreMessage is not null)
{
    ProgramLog.RestoreFailed(app.Logger, restoreMessage);
}

// What an interrupted upload, restore or backup left behind (R-057).
using (var sweepScope = app.Services.CreateScope())
{
    sweepScope.ServiceProvider.GetRequiredService<IBackupService>().SweepTemporaryFiles();
}

LoggingSetup.RegisterServerApiKey(
    app.Services.GetRequiredService<ISecretRegistry>(),
    app.Services.GetRequiredService<IOptionsMonitor<ServerOptions>>());

// The *arr pipeline order (Lidarr's Startup.Configure): request logging, URL
// base, static files, routing, authentication, authorization, then the URL-base redirect and the
// endpoints. The SPA fallback is registered last so it only sees paths no endpoint matched.
var urlBase = app.Services.GetRequiredService<IOptions<ServerOptions>>().Value.UrlBase;

app.UseSerilogRequestLogging(options =>
{
    options.Logger = app.Services.GetRequiredService<Serilog.ILogger>();

    // Path only: the query string can carry ?apikey=.
    options.IncludeQueryInRequestPath = false;
});
app.UsePathBase(new PathString(urlBase));
app.UseMiddleware<FrameProtectionMiddleware>();
app.UseRateLimiter();
app.UseMiddleware<RequestPageMiddleware>();
app.UseWondarrFrontend();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<AccessMiddleware>();
app.UseMiddleware<UrlBaseMiddleware>(urlBase);
app.MapControllers();

// Browsers cannot set headers on a WebSocket handshake, so the SignalR scheme also accepts the key, or the
// web UI's event token, as ?access_token= — which is why the hub gets its own policy rather than the API
// fallback. A stream opened with an event token is closed when the token ends.
app.MapHub<EventsHub>("/signalr/events", options => options.CloseOnAuthenticationExpiration = true)
    .RequireAuthorization("SignalR")
    .WithMetadata(new RequiresAccessAttribute(AccessLevel.Read));

// The API's description and its reference page at /docs are served without a key: they describe the
// open-source API surface and carry no data, and a browser opening /docs cannot send X-Api-Key.
// Every endpoint they describe still requires the key or the web UI's session.
app.MapOpenApi("/docs/{documentName}/openapi.json").AllowAnonymous();
app.MapScalarApiReference("/docs", options => options
        .WithTitle("Wondarr API")
        .WithOpenApiRoutePattern("/docs/{documentName}/openapi.json"))
    .AllowAnonymous();

app.MapWondarrRequestPage();
app.MapWondarrSpa();

app.Run();

/// <summary>
/// Entry point marker so integration tests can host the API with <c>WebApplicationFactory&lt;Program&gt;</c>.
/// </summary>
public partial class Program
{
}

/// <summary>Startup log messages written before any service owns a logger category.</summary>
internal static partial class ProgramLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Renamed {LegacyDatabase} to {Database} (the project is now called Wondarr)")]
    public static partial void AdoptedLegacyDatabase(Microsoft.Extensions.Logging.ILogger logger, string legacyDatabase, string database);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Message}")]
    public static partial void RestoreApplied(Microsoft.Extensions.Logging.ILogger logger, string message);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Message}")]
    public static partial void RestoreFailed(Microsoft.Extensions.Logging.ILogger logger, string message);
}

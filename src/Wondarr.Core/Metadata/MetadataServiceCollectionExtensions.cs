using System.Net;
using System.Reflection;
using Wondarr.Core.Configuration;
using Wondarr.Core.Identity;
using Wondarr.Core.Discover;
using Wondarr.Core.Importing;
using Wondarr.Core.Logging;
using Wondarr.Core.Lyrics;
using Wondarr.Core.Metadata.AcoustId;
using Wondarr.Core.Metadata.CoverArt;
using Wondarr.Core.Metadata.Deezer;
using Wondarr.Core.Metadata.Http;
using Wondarr.Core.Metadata.ITunes;
using Wondarr.Core.Metadata.LastFm;
using Wondarr.Core.Metadata.ListenBrainz;
using Wondarr.Core.Media;
using Wondarr.Core.Metadata.MusicBrainz;
using Wondarr.Core.MediaServers;
using Wondarr.Core.Plex;
using Wondarr.Core.Songs.ArtistImages;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;
using Polly.Timeout;

namespace Wondarr.Core.Metadata;

/// <summary>Registers the services owned by the metadata namespace.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>The key the MusicBrainz request-spacing gate is registered under.</summary>
    public const string MusicBrainzGateKey = "musicbrainz";

    /// <summary>The key the Cover Art Archive request-spacing gate is registered under.</summary>
    public const string CoverArtArchiveGateKey = "coverartarchive";

    /// <summary>The key the Deezer request-spacing gate is registered under.</summary>
    public const string DeezerGateKey = "deezer";

    /// <summary>The key the iTunes request-spacing gate is registered under.</summary>
    public const string ITunesGateKey = "itunes";

    /// <summary>The key the AcoustID request-spacing gate is registered under.</summary>
    public const string AcoustIdGateKey = "acoustid";

    /// <summary>The key the Last.fm request-spacing gate is registered under.</summary>
    public const string LastFmGateKey = "lastfm";

    /// <summary>The key the ListenBrainz Labs request-spacing gate is registered under.</summary>
    public const string ListenBrainzLabsGateKey = "listenbrainz-labs";

    /// <summary>The name of the <see cref="HttpClient"/> the Last.fm import-list providers and the song page read through.</summary>
    public const string LastFmClientName = "lastfm";

    /// <summary>The name of the <see cref="HttpClient"/> the ListenBrainz import-list providers read through.</summary>
    public const string ListenBrainzClientName = "listenbrainz";

    /// <summary>The path under <see cref="MetadataOptions.ListenBrainzBaseUrl"/> the import lists read ListenBrainz's 1.0 API from.</summary>
    public const string ListenBrainzApiPath = "1/";

    /// <summary>How long one Last.fm or ListenBrainz request may take.</summary>
    private static readonly TimeSpan ListClientTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long one attempt at the network may take (headers and body) for MusicBrainz, Cover Art
    /// Archive, Deezer and iTunes. Applied by <see cref="AttemptTimeoutHandler"/> after the spacing gate,
    /// so a queue or a <c>Retry-After</c> cooldown (up to <see cref="RetryAfterHeader.MaxWait"/>) is never
    /// cut short by it. <see cref="HttpClient.Timeout"/> would cover the gate wait and every retry, which
    /// is what turned a 3-minute cooldown into a 100 s timeout.
    /// </summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long one AcoustID attempt may take before the lookup is reported as unavailable.</summary>
    private static readonly TimeSpan AcoustIdAttemptTimeout = TimeSpan.FromSeconds(20);

    /// <summary>How long one Deezer request is spaced from the next: 50 requests per 5 seconds.</summary>
    private static readonly TimeSpan DeezerInterval = TimeSpan.FromMilliseconds(120);

    /// <summary>How long one Last.fm request is spaced from the next: four a second, under the five Last.fm allows.</summary>
    private static readonly TimeSpan LastFmInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>How long one ListenBrainz Labs request is spaced from the next: one a second.</summary>
    private static readonly TimeSpan ListenBrainzLabsInterval = TimeSpan.FromSeconds(1);

    /// <summary>How long one Cover Art Archive request is spaced from the next. Undocumented, so polite.</summary>
    private static readonly TimeSpan CoverArtArchiveInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>How long one iTunes request is spaced from the next: about 20 calls per minute.</summary>
    private static readonly TimeSpan ITunesInterval = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Adds the metadata options, the response cache, the per-host request-spacing gates and the
    /// MusicBrainz, Cover Art Archive, Deezer and iTunes clients, plus the cover-art chain.
    /// </summary>
    /// <param name="services">The service collection to extend.</param>
    /// <param name="configuration">Configuration to bind the <c>metadata</c> section from.</param>
    public static IServiceCollection AddWondarrMetadata(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(TimeProvider.System);

        services.AddOptions<MetadataOptions>()
            .Bind(configuration.GetSection("Metadata"))
            .ValidateOnStart();

        services.AddSingleton<IValidateOptions<MetadataOptions>, MetadataOptionsValidator>();
        services.AddSingleton<IPostConfigureOptions<MetadataOptions>, MetadataOptionsPostConfigure>();

        // The media tools section is bound here rather than in AddWondarrCore because that method takes
        // no IConfiguration; MediaToolsOptions is registered exactly like MetadataOptions above.
        services.AddOptions<MediaToolsOptions>()
            .Bind(configuration.GetSection("Media"))
            .ValidateOnStart();

        services.AddSingleton<IValidateOptions<MediaToolsOptions>, MediaToolsOptionsValidator>();

        services.AddOptions<AcoustIdOptions>()
            .Bind(configuration.GetSection("AcoustId"))
            .ValidateOnStart();

        services.AddSingleton<IValidateOptions<AcoustIdOptions>, AcoustIdOptionsValidator>();

        // The post-configure also hands the client key to the secret registry, so the redactor knows it.
        services.AddSingleton<IPostConfigureOptions<AcoustIdOptions>, AcoustIdOptionsPostConfigure>();

        // The Last.fm key is optional: with none the song page shows nothing from Last.fm.
        services.AddOptions<LastFmOptions>()
            .Bind(configuration.GetSection("LastFm"));

        services.AddSingleton<IPostConfigureOptions<LastFmOptions>, LastFmOptionsPostConfigure>();

        services.AddSingleton<IMetadataCache, MetadataCache>();

        // Keyed, so every HttpClient the factory builds and every handler rotation share one gate
        // per host: MusicBrainz allows one request per second across the whole process.
        services.AddKeyedSingleton(MusicBrainzGateKey, (serviceProvider, _) => new RequestSpacingGate(
            serviceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value.MusicBrainzRequestInterval,
            serviceProvider.GetRequiredService<TimeProvider>()));

        var musicBrainz = services.AddHttpClient<IMusicBrainzClient, MusicBrainzClient>((serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value;

            client.BaseAddress = new Uri(options.MusicBrainzBaseUrl, UriKind.Absolute);
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BuildUserAgent(options));
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        });

        musicBrainz.AddResilienceHandler("musicbrainz", (builder, context) =>
        {
            var options = context.ServiceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value;
            var timeProvider = context.ServiceProvider.GetRequiredService<TimeProvider>();

            builder.AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = 3,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = options.RetryBaseDelay,
                MaxDelay = RetryAfterHeader.MaxWait,

                // MusicBrainz answers 503 when throttled; when it sends Retry-After, obey it.
                DelayGenerator = RetryAfterDelay(context.ServiceProvider.GetRequiredService<TimeProvider>()),

                // A background caller (a sync, a pasted list) keeps all three retries and waits out
                // Retry-After. A person waiting on the Add songs page gets two, and a Retry-After past
                // the interactive budget is surfaced at once instead of hanging the page.
                ShouldHandle = args => ValueTask.FromResult(ShouldRetryInteractively(args, timeProvider)),
            });
        });

        // Registered after the retry pipeline, and therefore inside it: every attempt, the retries
        // included, waits for its own slot.
        musicBrainz.AddHttpMessageHandler(serviceProvider => new RequestSpacingHandler(
            serviceProvider.GetRequiredKeyedService<RequestSpacingGate>(MusicBrainzGateKey),
            ProviderKeys.MusicBrainz));

        // After the gate: the limit covers the network only, never the wait for a slot.
        musicBrainz.AddHttpMessageHandler(serviceProvider => AttemptLimit(serviceProvider, ProviderKeys.MusicBrainz));

        services.AddKeyedSingleton(CoverArtArchiveGateKey, (serviceProvider, _) => new RequestSpacingGate(
            CoverArtArchiveInterval,
            serviceProvider.GetRequiredService<TimeProvider>()));

        services.AddKeyedSingleton(DeezerGateKey, (serviceProvider, _) => new RequestSpacingGate(
            DeezerInterval,
            serviceProvider.GetRequiredService<TimeProvider>()));

        services.AddKeyedSingleton(ITunesGateKey, (serviceProvider, _) => new RequestSpacingGate(
            ITunesInterval,
            serviceProvider.GetRequiredService<TimeProvider>()));

        // AcoustID allows three requests per second per client key, retries included. The interval
        // comes from the options, whose validator refuses anything above that ceiling.
        services.AddKeyedSingleton(AcoustIdGateKey, (serviceProvider, _) => new RequestSpacingGate(
            serviceProvider.GetRequiredService<IOptions<AcoustIdOptions>>().Value.RequestInterval,
            serviceProvider.GetRequiredService<TimeProvider>()));

        var acoustId = services.AddHttpClient<IAcoustIdClient, AcoustIdClient>((serviceProvider, client) =>
        {
            var acoustIdOptions = serviceProvider.GetRequiredService<IOptions<AcoustIdOptions>>().Value;

            client.BaseAddress = new Uri(acoustIdOptions.BaseUrl, UriKind.Absolute);
            client.Timeout = Timeout.InfiniteTimeSpan;

            // The same identifying User-Agent MusicBrainz gets; AcoustID asks for one too.
            AddProviderHeaders(client, serviceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value);
        });

        // No retry pipeline: the client retries a throttle itself, because it has to read the error
        // code out of the body to tell a rate limit from a failure.
        acoustId.AddHttpMessageHandler(serviceProvider => new RequestSpacingHandler(
            serviceProvider.GetRequiredKeyedService<RequestSpacingGate>(AcoustIdGateKey),
            AcoustIdGateKey));

        // The client retries a throttle itself, so this is already one attempt.
        acoustId.AddHttpMessageHandler(serviceProvider => new AttemptTimeoutHandler(
            AcoustIdAttemptTimeout,
            "acoustid",
            serviceProvider.GetRequiredService<TimeProvider>()));

        var coverArtArchive = services.AddHttpClient<ICoverArtArchiveClient, CoverArtArchiveClient>(
            (serviceProvider, client) =>
            {
                var options = serviceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value;

                client.BaseAddress = new Uri(options.CoverArtArchiveBaseUrl, UriKind.Absolute);
                client.Timeout = Timeout.InfiniteTimeSpan;
                AddProviderHeaders(client, options);
            });

        // The front-image endpoint answers 307 and the 307 is the point: it is the stable URL. The
        // archive.org copy it points at changes whenever the storage layout or a merge does.
        coverArtArchive.ConfigurePrimaryHttpMessageHandler(
            () => new HttpClientHandler { AllowAutoRedirect = false });

        coverArtArchive.AddResilienceHandler("coverartarchive", (builder, context) =>
        {
            var options = context.ServiceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value;

            builder.AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = 3,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = options.RetryBaseDelay,
                MaxDelay = RetryAfterHeader.MaxWait,
                DelayGenerator = RetryAfterDelay(context.ServiceProvider.GetRequiredService<TimeProvider>()),
            });
        });

        coverArtArchive.AddHttpMessageHandler(serviceProvider => new RequestSpacingHandler(
            serviceProvider.GetRequiredKeyedService<RequestSpacingGate>(CoverArtArchiveGateKey),
            CoverArtArchiveGateKey));

        coverArtArchive.AddHttpMessageHandler(serviceProvider => AttemptLimit(serviceProvider, "coverartarchive"));

        var deezer = services.AddHttpClient<IDeezerClient, DeezerClient>((serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value;

            client.BaseAddress = new Uri(options.DeezerBaseUrl, UriKind.Absolute);
            client.Timeout = Timeout.InfiniteTimeSpan;
            AddProviderHeaders(client, options);
        });

        deezer.AddResilienceHandler("deezer", (builder, context) =>
        {
            var options = context.ServiceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value;

            builder.AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = 3,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = options.RetryBaseDelay,
                MaxDelay = RetryAfterHeader.MaxWait,

                // The quota handler below turns a code-4 body into a 429 with a Retry-After; obey it.
                DelayGenerator = RetryAfterDelay(context.ServiceProvider.GetRequiredService<TimeProvider>()),
            });
        });

        deezer.AddHttpMessageHandler(serviceProvider => new RequestSpacingHandler(
            serviceProvider.GetRequiredKeyedService<RequestSpacingGate>(DeezerGateKey),
            ProviderKeys.Deezer));

        deezer.AddHttpMessageHandler(serviceProvider => AttemptLimit(serviceProvider, ProviderKeys.Deezer));

        // Innermost, below the spacing handler: a retried attempt is spaced first, then inspected.
        deezer.AddHttpMessageHandler(() => new DeezerQuotaHandler());

        var itunes = services.AddHttpClient<IITunesClient, ITunesClient>((serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value;

            client.BaseAddress = new Uri(options.ITunesBaseUrl, UriKind.Absolute);
            client.Timeout = Timeout.InfiniteTimeSpan;
            AddProviderHeaders(client, options);
        });

        itunes.AddResilienceHandler("itunes", (builder, context) =>
        {
            var options = context.ServiceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value;

            builder.AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = 3,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = options.RetryBaseDelay,
                MaxDelay = RetryAfterHeader.MaxWait,
                DelayGenerator = RetryAfterDelay(context.ServiceProvider.GetRequiredService<TimeProvider>()),

                // iTunes answers 403 once the caller goes over ~20 requests a minute. That is a rate
                // limit, not a blip: retrying it only spends more of the budget, so it surfaces at once.
                ShouldHandle = args => ValueTask.FromResult(
                    args.Outcome.Exception is not null
                    || (args.Outcome.Result is { } response
                        && response.StatusCode != HttpStatusCode.Forbidden
                        && IsRetryable(response.StatusCode))),
            });
        });

        itunes.AddHttpMessageHandler(serviceProvider => new RequestSpacingHandler(
            serviceProvider.GetRequiredKeyedService<RequestSpacingGate>(ITunesGateKey),
            ITunesGateKey));

        itunes.AddHttpMessageHandler(serviceProvider => AttemptLimit(serviceProvider, "itunes"));

        // The import-list providers of Last.fm and ListenBrainz read through named clients rather
        // than typed ones: a provider's one operation is "read the next page of this list", which a
        // typed interface would only restate. They carry the same identifying User-Agent as the
        // metadata providers, because they fetch from the same kind of host.
        // One gate for every Last.fm request in the process, the import lists' and the song page's alike.
        services.AddKeyedSingleton(LastFmGateKey, (serviceProvider, _) => new RequestSpacingGate(
            LastFmInterval,
            serviceProvider.GetRequiredService<TimeProvider>()));

        var lastFm = services.AddHttpClient(LastFmClientName, (serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value;

            client.BaseAddress = new Uri(options.LastFmBaseUrl, UriKind.Absolute);
            client.Timeout = ListClientTimeout;
            AddProviderHeaders(client, options);
        });

        lastFm.AddResilienceHandler("lastfm", (builder, context) =>
        {
            var options = context.ServiceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value;

            builder.AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = 3,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = options.RetryBaseDelay,
                ShouldRetryAfterHeader = true,

                // A 429 is the quota being spent. LastFmClient reads its Retry-After itself and holds
                // every call back for that long; retrying here would only spend more of the budget
                // (and wait out the five seconds a song page allows).
                ShouldHandle = args => ValueTask.FromResult(
                    args.Outcome.Exception is not null
                    || (args.Outcome.Result is { } response
                        && response.StatusCode != HttpStatusCode.TooManyRequests
                        && IsRetryable(response.StatusCode))),
            });
        });

        // Inside the retry pipeline, so every attempt waits for its own slot.
        lastFm.AddHttpMessageHandler(serviceProvider => new RequestSpacingHandler(
            serviceProvider.GetRequiredKeyedService<RequestSpacingGate>(LastFmGateKey),
            LastFmGateKey));

        // One record of a Last.fm rate limit for the whole process: the song page and the import lists share it.
        services.AddSingleton<ILastFmBackOff, LastFmBackOff>();
        services.AddSingleton<ILastFmClient, LastFmClient>();

        // Scoped, resolved by a factory: the process environment is a plain IDictionary rather than a
        // service, and is read once per scope like the other settings services do.
        services.AddScoped<IMetadataSettingsService>(serviceProvider => new MetadataSettingsService(
            serviceProvider.GetRequiredService<IOptionsMonitor<AcoustIdOptions>>(),
            serviceProvider.GetRequiredService<IOptionsMonitor<LastFmOptions>>(),
            serviceProvider.GetRequiredService<IConfigFileWriter>(),
            serviceProvider.GetRequiredService<IAcoustIdClient>(),
            serviceProvider.GetRequiredService<ILastFmClient>(),
            serviceProvider.GetRequiredService<ISecretRegistry>(),
            Environment.GetEnvironmentVariables(),
            serviceProvider.GetRequiredService<ILogger<MetadataSettingsService>>()));

        var listenBrainz = services.AddHttpClient(ListenBrainzClientName, (serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value;

            client.BaseAddress = new Uri(new Uri(options.ListenBrainzBaseUrl, UriKind.Absolute), ListenBrainzApiPath);
            client.Timeout = ListClientTimeout;
            AddProviderHeaders(client, options);
        });

        listenBrainz.AddResilienceHandler("listenbrainz", (builder, context) =>
        {
            var options = context.ServiceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value;

            builder.AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = 3,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = options.RetryBaseDelay,
                ShouldRetryAfterHeader = true,

                // A 429 is the quota being spent, and the provider reads X-RateLimit-Reset-In itself:
                // retrying it would only spend more of the budget, so it surfaces at once.
                ShouldHandle = args => ValueTask.FromResult(
                    args.Outcome.Exception is not null
                    || (args.Outcome.Result is { } response
                        && response.StatusCode != HttpStatusCode.TooManyRequests
                        && IsRetryable(response.StatusCode))),
            });
        });

        // ListenBrainz Labs (similar recordings, for Discover) has its own host and its own gate: one
        // request a second, and a Retry-After from a 429 holds every later caller back.
        services.AddKeyedSingleton(ListenBrainzLabsGateKey, (serviceProvider, _) => new RequestSpacingGate(
            ListenBrainzLabsInterval,
            serviceProvider.GetRequiredService<TimeProvider>()));

        var listenBrainzLabs = services.AddHttpClient<IListenBrainzLabsClient, ListenBrainzLabsClient>(
            (serviceProvider, client) =>
            {
                var options = serviceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value;

                client.BaseAddress = new Uri(options.ListenBrainzLabsBaseUrl, UriKind.Absolute);
                client.Timeout = Timeout.InfiniteTimeSpan;
                AddProviderHeaders(client, options);
            });

        listenBrainzLabs.AddHttpMessageHandler(serviceProvider => new RequestSpacingHandler(
            serviceProvider.GetRequiredKeyedService<RequestSpacingGate>(ListenBrainzLabsGateKey),
            ListenBrainzLabsClient.Provider));

        listenBrainzLabs.AddHttpMessageHandler(serviceProvider => AttemptLimit(serviceProvider, ListenBrainzLabsClient.Provider));

        // The cover client the import pipeline downloads embedded artwork with. Named rather than
        // typed: its one operation is "GET this image URL and hand me the bytes", which a typed
        // client interface would only restate. It carries the same identifying User-Agent as the
        // metadata providers, because it fetches from the same hosts.
        services.AddHttpClient(CoverFetcher.ClientName, (serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value;

            client.Timeout = CoverFetcher.Timeout;
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BuildUserAgent(options));
        });

        // The client that downloads artist photos from Deezer's image servers. Redirects are off, so the
        // downloader sees each one and checks its destination like the first URL.
        services.AddHttpClient(ArtistPhotoDownloader.ClientName, (serviceProvider, client) =>
            {
                var options = serviceProvider.GetRequiredService<IOptions<MetadataOptions>>().Value;

                client.Timeout = ArtistPhotoDownloader.Timeout;
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BuildUserAgent(options));
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddTransient<IArtistPhotoDownloader, ArtistPhotoDownloader>();

        // One gate for the whole process: it is what makes concurrent requests share one download per artist.
        services.AddSingleton<ArtistPhotoGate>();
        services.AddTransient<IArtistPhotoService, ArtistPhotoService>();

        // Transient, not singleton: it takes the transient clients, and it holds no state of its own.
        services.AddTransient<ICoverArtResolver, CoverArtResolver>();

        // Likewise transient: the identity resolver reads the clients and keeps nothing between calls.
        services.AddTransient<IIdentityResolver, IdentityResolver>();

        // The Plex client and connection service live in their own namespace; this method is where the
        // configuration reaches Core, so it is where they are registered.
        services.AddWondarrPlex(configuration);

        // Jellyfin and Navidrome scan requests, and the notifier that fans a request out to them and to Plex.
        services.AddWondarrMediaServers(configuration);

        // Lyrics come from LRCLIB, which is not one of the metadata providers but is registered with the
        // same identifying User-Agent and the same shape of client.
        services.AddWondarrLyrics(configuration);

        // Discover reads the clients above (and Last.fm and Deezer) for song suggestions.
        services.AddWondarrDiscover(configuration);
        services.AddWondarrDeezerPreviews(configuration);

        return services;
    }

    /// <summary>Sends every provider the same identifying headers.</summary>
    internal static void AddProviderHeaders(HttpClient client, MetadataOptions options)
    {
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", BuildUserAgent(options));
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
    }

    /// <summary>
    /// The MusicBrainz retry decision. Transient failures and statuses are retried; for an interactive
    /// request, at most twice and never when the host asks for more than the interactive budget.
    /// </summary>
    private static bool ShouldRetryInteractively(RetryPredicateArguments<HttpResponseMessage> args, TimeProvider timeProvider)
    {
        var interactive = InteractiveRequests.IsActive;

        if (interactive && args.AttemptNumber >= InteractiveRequests.MaxRetries)
        {
            return false;
        }

        if (args.Outcome.Exception is { } exception)
        {
            return exception is HttpRequestException
                or TimeoutRejectedException
                || (exception is TaskCanceledException && !args.Context.CancellationToken.IsCancellationRequested);
        }

        if (args.Outcome.Result is not { } response || !IsRetryable(response.StatusCode))
        {
            return false;
        }

        return !(interactive
            && RetryAfterHeader.Read(response, timeProvider.GetUtcNow()) is { } wait
            && wait > InteractiveRequests.MaxWait);
    }

    /// <summary>
    /// The retry delay a <c>Retry-After</c> asks for, capped at <see cref="RetryAfterHeader.MaxWait"/>;
    /// no header leaves the exponential backoff in charge. This replaces the pipeline's own
    /// <c>ShouldRetryAfterHeader</c> because Polly's <c>MaxDelay</c> does not cap a delay generator's
    /// answer, and a host asking for two hours would otherwise be obeyed for two hours.
    /// </summary>
    private static Func<RetryDelayGeneratorArguments<HttpResponseMessage>, ValueTask<TimeSpan?>> RetryAfterDelay(
        TimeProvider timeProvider) =>
        args => ValueTask.FromResult(
            args.Outcome.Result is { } response
                ? RetryAfterHeader.Read(response, timeProvider.GetUtcNow())
                : null);

    private static AttemptTimeoutHandler AttemptLimit(IServiceProvider serviceProvider, string provider) =>
        new(AttemptTimeout, provider, serviceProvider.GetRequiredService<TimeProvider>());

    /// <summary>Whether a status is the kind worth another attempt.</summary>
    private static bool IsRetryable(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.RequestTimeout
        || statusCode == HttpStatusCode.TooManyRequests
        || (int)statusCode >= 500;

    /// <summary>
    /// Builds the User-Agent MusicBrainz asks for: application, version and contact URL.
    /// </summary>
    private static string BuildUserAgent(MetadataOptions options)
    {
        var version = Assembly.GetEntryAssembly()
            ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion ?? "0.0.0";

        // Informational versions carry the source revision after a '+'; that is build noise here.
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            version = version[..plus];
        }

        return $"Wondarr/{version} ( {options.ContactUrl} )";
    }
}

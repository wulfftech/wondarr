using Wondarr.Core.HealthCheck;
using Wondarr.Core.Importing;
using Wondarr.Core.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Wondarr.Core.MediaServers;

/// <summary>Registers the services owned by the media server namespace.</summary>
public static class MediaServersServiceCollectionExtensions
{
    /// <summary>How long one request to a media server may take.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Adds the Jellyfin, Navidrome and autopulse clients, the connection service, the scan updater, the
    /// <see cref="ILibraryScanNotifier"/> that fans a request out to Plex and to them, and the health
    /// checks. Registered next to <c>AddWondarrPlex</c>, whose updater the notifier needs.
    /// </summary>
    /// <param name="services">The service collection to extend.</param>
    /// <param name="configuration">The application configuration.</param>
    public static IServiceCollection AddWondarrMediaServers(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(TimeProvider.System);

        // No retry pipeline: a scan request that is retried automatically is at best wasted work, and
        // the updater already retries on its own schedule. Redirects are off: a 3xx can name another
        // host, and the credentials in the request survive that hop.
        services.AddHttpClient(JellyfinClient.ClientName, client => client.Timeout = RequestTimeout)
            .ConfigurePrimaryHttpMessageHandler(NoRedirects);
        services.AddHttpClient(NavidromeClient.ClientName, client => client.Timeout = RequestTimeout)
            .ConfigurePrimaryHttpMessageHandler(NoRedirects);

        services.AddHttpClient(AutopulseClient.ClientName, client => client.Timeout = RequestTimeout)
            .ConfigurePrimaryHttpMessageHandler(NoRedirects);

        services.AddScoped<IJellyfinClient, JellyfinClient>();
        services.AddScoped<INavidromeClient, NavidromeClient>();
        services.AddScoped<IAutopulseClient, AutopulseClient>();
        services.AddScoped<IMediaServerConnectionService, MediaServerConnectionService>();

        // One instance is the import handler, the hosted service and the interface the notifier asks
        // for: the pending batches live in it, so a second copy would scan twice.
        services.AddSingleton<MediaServerUpdater>();
        services.AddSingleton<IMediaServerUpdater>(provider => provider.GetRequiredService<MediaServerUpdater>());
        services.AddSingleton<IHandle<SongImportedEvent>>(provider => provider.GetRequiredService<MediaServerUpdater>());
        services.AddHostedService(provider => provider.GetRequiredService<MediaServerUpdater>());

        // Plex's updater is an ILibraryScanNotifier too, and is registered as IPlexLibraryUpdater, so the
        // two never compete for this service type: callers ask for the notifier and get the fan-out.
        services.AddSingleton<ILibraryScanNotifier, LibraryScanNotifier>();

        // Scoped like Plex's: reading the connection needs the scoped DbContext.
        services.AddScoped<IHealthCheck>(provider => new MediaServerHealthCheck(
            MediaServerKind.Jellyfin,
            provider.GetRequiredService<IMediaServerUpdater>(),
            provider.GetRequiredService<IMediaServerConnectionService>()));
        services.AddScoped<IHealthCheck>(provider => new MediaServerHealthCheck(
            MediaServerKind.Navidrome,
            provider.GetRequiredService<IMediaServerUpdater>(),
            provider.GetRequiredService<IMediaServerConnectionService>()));
        services.AddScoped<IHealthCheck>(provider => new MediaServerHealthCheck(
            MediaServerKind.Autopulse,
            provider.GetRequiredService<IMediaServerUpdater>(),
            provider.GetRequiredService<IMediaServerConnectionService>()));

        return services;
    }

    private static HttpMessageHandler NoRedirects() => new SocketsHttpHandler { AllowAutoRedirect = false };
}

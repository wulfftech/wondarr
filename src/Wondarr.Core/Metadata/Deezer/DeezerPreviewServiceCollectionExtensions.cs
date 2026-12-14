using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Wondarr.Core.Metadata.Deezer;

/// <summary>Registers the Deezer preview check of the import's verification step.</summary>
public static class DeezerPreviewServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="DeezerPreviewOptions"/> (the <c>deezer_preview</c> section; YAML and
    /// <c>APP__DEEZER_PREVIEW__…</c> both reach it as <c>DeezerPreview</c>), the preview source and its
    /// download client: https only, no redirects, 15 s.
    /// </summary>
    /// <param name="services">The service collection to extend.</param>
    /// <param name="configuration">Configuration to bind the <c>deezer_preview</c> section from.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddWondarrDeezerPreviews(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<DeezerPreviewOptions>()
            .Bind(configuration.GetSection("DeezerPreview"));

        services.AddHttpClient(DeezerPreviewSource.HttpClientName, client =>
            {
                client.Timeout = DeezerPreviewSource.DownloadTimeout;
                client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "audio/mpeg");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

        // Transient, like the verifier: it takes the typed Deezer client.
        services.AddTransient<IDeezerPreviewSource, DeezerPreviewSource>();

        return services;
    }
}

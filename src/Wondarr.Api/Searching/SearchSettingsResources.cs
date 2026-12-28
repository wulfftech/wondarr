using Wondarr.Core.Searching;

namespace Wondarr.Api.Searching;

/// <summary>The search setting of Settings &gt; Indexers.</summary>
/// <param name="TorrentsBeforeYouTube">Whether an automatic search asks torrents and usenet before YouTube.</param>
/// <param name="TorrentsBeforeYouTubeLocked">Whether the environment sets it (<c>APP__SEARCH__TORRENTS_BEFORE_YOUTUBE</c>), so it cannot be changed here.</param>
public sealed record SearchSettingsResource(bool TorrentsBeforeYouTube, bool TorrentsBeforeYouTubeLocked)
{
    /// <summary>Maps the service's settings onto the resource.</summary>
    /// <param name="settings">The settings to map.</param>
    public static SearchSettingsResource From(SearchSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return new SearchSettingsResource(settings.TorrentsBeforeYouTube, settings.TorrentsBeforeYouTubeLocked);
    }
}

/// <summary>A change to the search settings. An absent field is left alone.</summary>
/// <param name="TorrentsBeforeYouTube">Whether to ask torrents and usenet before YouTube.</param>
public sealed record SearchSettingsUpdateResource(bool? TorrentsBeforeYouTube = null);

using System.Collections;
using Microsoft.Extensions.Options;
using Wondarr.Core.Configuration;

namespace Wondarr.Core.Searching;

/// <summary>The search setting the UI edits (Settings &gt; Indexers).</summary>
/// <param name="TorrentsBeforeYouTube">Whether an automatic search asks torrents and usenet before YouTube.</param>
/// <param name="TorrentsBeforeYouTubeLocked">Whether the environment sets it (<c>APP__SEARCH__TORRENTS_BEFORE_YOUTUBE</c>), so it cannot be changed here.</param>
public sealed record SearchSettings(bool TorrentsBeforeYouTube, bool TorrentsBeforeYouTubeLocked);

/// <summary>How an update of the search settings ended.</summary>
/// <param name="Success">Whether the setting was written.</param>
/// <param name="Errors">Why it was refused.</param>
public sealed record SearchSettingsResult(bool Success, IReadOnlyList<string> Errors);

/// <summary>Reads and writes <c>search.torrents_before_youtube</c>.</summary>
public interface ISearchSettingsService
{
    /// <summary>Reports the setting and whether the environment owns it.</summary>
    SearchSettings Current();

    /// <summary>Writes the setting to <c>config.yml</c>; the options reload, so no restart is needed.</summary>
    /// <param name="torrentsBeforeYouTube">The new value, or <see langword="null"/> to leave it alone.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task<SearchSettingsResult> UpdateAsync(bool? torrentsBeforeYouTube, CancellationToken cancellationToken);
}

/// <summary>
/// The default <see cref="ISearchSettingsService"/>. A value the environment owns is refused rather than
/// silently overridden, the way the other settings pages do it.
/// </summary>
public sealed class SearchSettingsService : ISearchSettingsService
{
    private const string Section = "search";
    private const string Key = "torrents_before_youtube";
    private const string EnvironmentVariable = "APP__SEARCH__TORRENTS_BEFORE_YOUTUBE";

    private readonly IOptionsMonitor<SearchOptions> _options;
    private readonly IConfigFileWriter _writer;
    private readonly bool _locked;

    /// <summary>Initialises a new instance of the <see cref="SearchSettingsService"/> class.</summary>
    /// <param name="options">The live options, which already include the environment.</param>
    /// <param name="writer">Writes <c>config.yml</c> and reloads the configuration.</param>
    /// <param name="environment">The process environment, used to find the settings the environment owns.</param>
    public SearchSettingsService(
        IOptionsMonitor<SearchOptions> options,
        IConfigFileWriter writer,
        IDictionary environment)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(environment);

        _options = options;
        _writer = writer;
        _locked = EnvironmentOverrides.SectionKeys(environment, "SEARCH").Contains("torrentsbeforeyoutube");
    }

    /// <inheritdoc />
    public SearchSettings Current() => new(_options.CurrentValue.TorrentsBeforeYouTube, _locked);

    /// <inheritdoc />
    public async Task<SearchSettingsResult> UpdateAsync(bool? torrentsBeforeYouTube, CancellationToken cancellationToken)
    {
        if (torrentsBeforeYouTube is null)
        {
            return new SearchSettingsResult(true, []);
        }

        if (_locked)
        {
            return new SearchSettingsResult(
                false,
                [$"torrentsBeforeYouTube is set by the environment variable {EnvironmentVariable} and cannot be changed here"]);
        }

        await _writer
            .UpdateSectionAsync(
                Section,
                new Dictionary<string, object?> { [Key] = torrentsBeforeYouTube.Value },
                cancellationToken)
            .ConfigureAwait(false);

        return new SearchSettingsResult(true, []);
    }
}

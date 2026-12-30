using System.Collections;
using Microsoft.Extensions.Options;
using Wondarr.Core.Configuration;

namespace Wondarr.Core.Searching;

/// <summary>The search settings the UI edits (Settings &gt; Indexers).</summary>
/// <param name="TorrentsBeforeYouTube">Whether an automatic search asks torrents and usenet before YouTube.</param>
/// <param name="TorrentsBeforeYouTubeLocked">Whether the environment sets it (<c>APP__SEARCH__TORRENTS_BEFORE_YOUTUBE</c>), so it cannot be changed here.</param>
/// <param name="BestQualityFirst">Whether the best quality wins over the highest score, and a search goes on until the cutoff is met.</param>
/// <param name="BestQualityFirstLocked">Whether the environment sets it (<c>APP__SEARCH__BEST_QUALITY_FIRST</c>), so it cannot be changed here.</param>
public sealed record SearchSettings(
    bool TorrentsBeforeYouTube,
    bool TorrentsBeforeYouTubeLocked,
    bool BestQualityFirst,
    bool BestQualityFirstLocked);

/// <summary>How an update of the search settings ended.</summary>
/// <param name="Success">Whether the change was written.</param>
/// <param name="Errors">Why it was refused.</param>
public sealed record SearchSettingsResult(bool Success, IReadOnlyList<string> Errors);

/// <summary>Reads and writes <c>search.torrents_before_youtube</c> and <c>search.best_quality_first</c>.</summary>
public interface ISearchSettingsService
{
    /// <summary>Reports the settings and whether the environment owns them.</summary>
    SearchSettings Current();

    /// <summary>Writes the change to <c>config.yml</c>; the options reload, so no restart is needed.</summary>
    /// <param name="torrentsBeforeYouTube">The new value, or <see langword="null"/> to leave it alone.</param>
    /// <param name="bestQualityFirst">The new value, or <see langword="null"/> to leave it alone.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task<SearchSettingsResult> UpdateAsync(
        bool? torrentsBeforeYouTube,
        bool? bestQualityFirst,
        CancellationToken cancellationToken);
}

/// <summary>
/// The default <see cref="ISearchSettingsService"/>. A value the environment owns is refused rather than
/// silently overridden, the way the other settings pages do it.
/// </summary>
public sealed class SearchSettingsService : ISearchSettingsService
{
    private const string Section = "search";

    private readonly IOptionsMonitor<SearchOptions> _options;
    private readonly IConfigFileWriter _writer;
    private readonly bool _torrentsBeforeYouTubeLocked;
    private readonly bool _bestQualityFirstLocked;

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

        var locked = EnvironmentOverrides.SectionKeys(environment, "SEARCH");
        _torrentsBeforeYouTubeLocked = locked.Contains("torrentsbeforeyoutube");
        _bestQualityFirstLocked = locked.Contains("bestqualityfirst");
    }

    /// <inheritdoc />
    public SearchSettings Current() => new(
        _options.CurrentValue.TorrentsBeforeYouTube,
        _torrentsBeforeYouTubeLocked,
        _options.CurrentValue.BestQualityFirst,
        _bestQualityFirstLocked);

    /// <inheritdoc />
    public async Task<SearchSettingsResult> UpdateAsync(
        bool? torrentsBeforeYouTube,
        bool? bestQualityFirst,
        CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, object?>();
        var errors = new List<string>();

        Collect("torrentsBeforeYouTube", "torrents_before_youtube", torrentsBeforeYouTube, _torrentsBeforeYouTubeLocked);
        Collect("bestQualityFirst", "best_quality_first", bestQualityFirst, _bestQualityFirstLocked);

        if (errors.Count > 0)
        {
            return new SearchSettingsResult(false, errors);
        }

        if (values.Count > 0)
        {
            await _writer.UpdateSectionAsync(Section, values, cancellationToken).ConfigureAwait(false);
        }

        return new SearchSettingsResult(true, []);

        void Collect(string field, string key, bool? value, bool locked)
        {
            if (value is null)
            {
                return;
            }

            if (locked)
            {
                errors.Add($"{field} is set by the environment variable APP__SEARCH__{key.ToUpperInvariant()} and cannot be changed here");
            }
            else
            {
                values[key] = value;
            }
        }
    }
}

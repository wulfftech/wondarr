using System.Collections;
using Microsoft.Extensions.Options;
using Wondarr.Core.Configuration;
using Wondarr.Core.Organizer;

namespace Wondarr.Core.Importing;

/// <summary>The import settings the UI edits (Settings &gt; Download clients).</summary>
/// <param name="CleanLeftoverFolders">Whether an import cleans up what the download left behind.</param>
/// <param name="CleanLeftoverFoldersLocked">Whether the environment sets it (<c>APP__IMPORT__CLEAN_LEFTOVER_FOLDERS</c>), so it cannot be changed here.</param>
/// <param name="RemoveFinishedTorrents">Whether finished torrents Wondarr added are removed with their data.</param>
/// <param name="RemoveFinishedTorrentsLocked">Whether the environment sets it (<c>APP__IMPORT__REMOVE_FINISHED_TORRENTS</c>), so it cannot be changed here.</param>
public sealed record ImportSettings(
    bool CleanLeftoverFolders,
    bool CleanLeftoverFoldersLocked,
    bool RemoveFinishedTorrents,
    bool RemoveFinishedTorrentsLocked);

/// <summary>A change to the import settings; a null value is left alone.</summary>
/// <param name="CleanLeftoverFolders">The new value of <c>import.clean_leftover_folders</c>.</param>
/// <param name="RemoveFinishedTorrents">The new value of <c>import.remove_finished_torrents</c>.</param>
public sealed record ImportSettingsUpdate(bool? CleanLeftoverFolders = null, bool? RemoveFinishedTorrents = null);

/// <summary>How an update of the import settings ended.</summary>
/// <param name="Success">Whether the settings were written.</param>
/// <param name="Errors">Why they were refused.</param>
public sealed record ImportSettingsResult(bool Success, IReadOnlyList<string> Errors);

/// <summary>Reads and writes <c>import.clean_leftover_folders</c> and <c>import.remove_finished_torrents</c>.</summary>
public interface IImportSettingsService
{
    /// <summary>Reports the settings and whether the environment owns them.</summary>
    ImportSettings Current();

    /// <summary>
    /// Writes the settings to <c>config.yml</c>; the options reload, so no restart is needed. Nothing is
    /// written when any of them is refused.
    /// </summary>
    /// <param name="update">The new values.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task<ImportSettingsResult> UpdateAsync(ImportSettingsUpdate update, CancellationToken cancellationToken);
}

/// <summary>
/// The default <see cref="IImportSettingsService"/>. A value the environment owns is refused rather than
/// silently overridden, the way the other settings pages do it.
/// </summary>
public sealed class ImportSettingsService : IImportSettingsService
{
    private const string Section = "import";

    private readonly IOptionsMonitor<ImportOptions> _options;
    private readonly IConfigFileWriter _writer;
    private readonly bool _cleanLocked;
    private readonly bool _removeLocked;

    /// <summary>Initialises a new instance of the <see cref="ImportSettingsService"/> class.</summary>
    /// <param name="options">The live options, which already include the environment.</param>
    /// <param name="writer">Writes <c>config.yml</c> and reloads the configuration.</param>
    /// <param name="environment">The process environment, used to find the settings the environment owns.</param>
    public ImportSettingsService(
        IOptionsMonitor<ImportOptions> options,
        IConfigFileWriter writer,
        IDictionary environment)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(environment);

        var owned = EnvironmentOverrides.SectionKeys(environment, "IMPORT");

        _options = options;
        _writer = writer;
        _cleanLocked = owned.Contains("cleanleftoverfolders");
        _removeLocked = owned.Contains("removefinishedtorrents");
    }

    /// <inheritdoc />
    public ImportSettings Current()
    {
        var options = _options.CurrentValue;

        return new ImportSettings(options.CleanLeftoverFolders, _cleanLocked, options.RemoveFinishedTorrents, _removeLocked);
    }

    /// <inheritdoc />
    public async Task<ImportSettingsResult> UpdateAsync(ImportSettingsUpdate update, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);

        var values = new Dictionary<string, object?>();
        var errors = new List<string>();

        Collect(update.CleanLeftoverFolders, _cleanLocked, "cleanLeftoverFolders", "clean_leftover_folders", values, errors);
        Collect(update.RemoveFinishedTorrents, _removeLocked, "removeFinishedTorrents", "remove_finished_torrents", values, errors);

        if (errors.Count > 0)
        {
            return new ImportSettingsResult(false, errors);
        }

        if (values.Count > 0)
        {
            await _writer.UpdateSectionAsync(Section, values, cancellationToken).ConfigureAwait(false);
        }

        return new ImportSettingsResult(true, []);
    }

    /// <summary>Takes one named value into the write, or says why it cannot be changed.</summary>
    private static void Collect(
        bool? value,
        bool locked,
        string field,
        string key,
        Dictionary<string, object?> values,
        List<string> errors)
    {
        if (value is null)
        {
            return;
        }

        if (locked)
        {
            errors.Add($"{field} is set by the environment variable APP__IMPORT__{key.ToUpperInvariant()} and cannot be changed here");

            return;
        }

        values[key] = value.Value;
    }
}

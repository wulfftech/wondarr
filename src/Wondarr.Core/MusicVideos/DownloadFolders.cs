using Microsoft.Extensions.Configuration;
using Wondarr.Core.Configuration;

namespace Wondarr.Core.MusicVideos;

/// <summary>
/// The folders Wondarr downloads into. The video folder may not overlap one: its scan would list unfinished downloads
/// as the user's videos.
/// </summary>
public sealed class DownloadFolders
{
    private readonly WondarrPaths _paths;
    private readonly IConfiguration? _configuration;

    /// <summary>Initialises a new instance of the <see cref="DownloadFolders"/> class.</summary>
    /// <param name="paths">The defaults of the folders that are not set.</param>
    /// <param name="configuration">The live configuration; the download folders belong to the sources' own options. The defaults when absent.</param>
    public DownloadFolders(WondarrPaths paths, IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(paths);

        _paths = paths;
        _configuration = configuration;
    }

    /// <summary>Why <paramref name="root"/> cannot be the video root, or <see langword="null"/> when no download folder overlaps it.</summary>
    /// <param name="root">The folder.</param>
    public string? Problem(string root)
    {
        (string Name, string Folder)[] folders =
        [
            ("Soulseek", Configured("Soulseek:DownloadsDir", _paths.DefaultSoulseekDownloads)),
            ("Soulseek", Configured("Soulseek:IncompleteDir", _paths.DefaultSoulseekIncomplete)),
            ("YouTube", Configured("YouTube:DownloadsDir", _paths.DefaultYouTubeDownloads)),
        ];

        foreach (var (name, folder) in folders)
        {
            if (MusicVideoRootRules.Overlaps(root, folder))
            {
                return $"rootPath overlaps the {name} download folder '{folder}'; unfinished downloads would be listed as your videos.";
            }
        }

        return null;
    }

    private string Configured(string key, string fallback) =>
        _configuration?[key] is { } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;
}

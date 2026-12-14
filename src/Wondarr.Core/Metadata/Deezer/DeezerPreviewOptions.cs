namespace Wondarr.Core.Metadata.Deezer;

/// <summary>
/// The <c>deezer_preview</c> section of <c>config.yml</c> (env <c>APP__DEEZER_PREVIEW__ENABLED</c>).
/// </summary>
public sealed class DeezerPreviewOptions
{
    /// <summary>
    /// Whether a file AcoustID cannot vouch for is checked against its Deezer preview
    /// (MATCHING_ENGINE.md §6.5). On by default; turn it off to keep Wondarr from contacting Deezer's
    /// preview servers.
    /// </summary>
    public bool Enabled { get; set; } = true;
}

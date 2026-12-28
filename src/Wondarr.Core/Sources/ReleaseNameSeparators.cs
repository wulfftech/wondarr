using System.Text.RegularExpressions;

namespace Wondarr.Core.Sources;

/// <summary>
/// Puts back the hyphens an indexer dropped from a release name. Some list "Artist - Album (1977) [24-48]"
/// as "Artist  Album (1977) [24 48]": every hyphen is gone, and the spaces around it are what is left.
/// </summary>
public static partial class ReleaseNameSeparators
{
    /// <summary>
    /// The name with each run of two or more spaces between words read as " - ". A name that still has a
    /// hyphen is returned as it is: its own hyphens separate it, and a double space there is only a typo.
    /// </summary>
    /// <param name="releaseName">The release name, as the indexer lists it.</param>
    public static string Restore(string releaseName)
    {
        ArgumentNullException.ThrowIfNull(releaseName);

        return releaseName.Contains('-', StringComparison.Ordinal)
            ? releaseName
            : SpaceRun().Replace(releaseName.Trim(), " - ");
    }

    [GeneratedRegex(@"\s{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex SpaceRun();
}

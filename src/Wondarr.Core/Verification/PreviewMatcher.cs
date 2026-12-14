using System.Numerics;

namespace Wondarr.Core.Verification;

/// <summary>What comparing a short clip against a whole track says.</summary>
public enum PreviewVerdict
{
    /// <summary>The clip is in the track: the same recording.</summary>
    Match,

    /// <summary>The clip is nowhere in the track: another recording.</summary>
    Mismatch,

    /// <summary>The comparison cannot say: too little to compare, or too close to call.</summary>
    Inconclusive,
}

/// <summary>The verdict and the best alignment it rests on.</summary>
/// <param name="Verdict">What the comparison says.</param>
/// <param name="ErrorRate">The share of differing bits at the best alignment, or <c>null</c> when nothing was compared.</param>
/// <param name="Offset">Where the clip's first item falls in the track (negative when it hangs over the start), or <c>null</c>.</param>
public sealed record PreviewComparison(PreviewVerdict Verdict, double? ErrorRate, int? Offset);

/// <summary>
/// Finds a Chromaprint clip inside a whole track's fingerprint: the clip is slid over the track and the
/// share of differing bits is taken at every offset; the lowest decides. The same recording in another
/// release or a lossy re-encode stays at 0.08 or under and the same recording in all its forms at up to
/// 0.18; edits, live takes, demos and karaoke start at 0.26, and unrelated songs at 0.39 (MATCHING_ENGINE.md §6.5).
/// </summary>
/// <remarks>
/// The thresholds leave the band between them inconclusive. An alternative mix of the same performance
/// can also match: only the length check separates those.
/// </remarks>
public static class PreviewMatcher
{
    /// <summary>At or below this share of differing bits the clip is in the track.</summary>
    public const double MatchAtOrBelow = 0.20;

    /// <summary>At or above this share of differing bits the clip is not in the track.</summary>
    public const double MismatchAtOrAbove = 0.35;

    /// <summary>The fewest items a clip may have (about 10 s) and still say anything.</summary>
    public const int MinimumClipItems = 80;

    /// <summary>The largest share of the clip that may hang over either end of the track.</summary>
    private const double MaxOverhang = 0.10;

    /// <summary>The share of distinct items below which a clip is silence or a steady tone.</summary>
    private const double MinimumDistinct = 0.25;

    /// <summary>Compares a clip with a track.</summary>
    /// <param name="clip">The clip's raw fingerprint items.</param>
    /// <param name="track">The whole track's raw fingerprint items.</param>
    /// <returns>The verdict at the best alignment.</returns>
    public static PreviewComparison Compare(IReadOnlyList<uint> clip, IReadOnlyList<uint> track)
    {
        ArgumentNullException.ThrowIfNull(clip);
        ArgumentNullException.ThrowIfNull(track);

        var inconclusive = new PreviewComparison(PreviewVerdict.Inconclusive, null, null);

        if (clip.Count < MinimumClipItems || track.Count < clip.Count)
        {
            return inconclusive;
        }

        if (new HashSet<uint>(clip).Count < clip.Count * MinimumDistinct)
        {
            return inconclusive;
        }

        var overhang = (int)Math.Floor(clip.Count * MaxOverhang);
        var best = double.MaxValue;
        var bestOffset = 0;

        for (var offset = -overhang; offset <= track.Count - clip.Count + overhang; offset++)
        {
            var from = Math.Max(0, -offset);
            var to = Math.Min(clip.Count, track.Count - offset);

            if (to <= from)
            {
                continue;
            }

            var differing = 0;

            for (var i = from; i < to; i++)
            {
                differing += BitOperations.PopCount(clip[i] ^ track[offset + i]);
            }

            var rate = differing / (32.0 * (to - from));

            if (rate < best)
            {
                best = rate;
                bestOffset = offset;
            }
        }

        var verdict = best <= MatchAtOrBelow
            ? PreviewVerdict.Match
            : best >= MismatchAtOrAbove ? PreviewVerdict.Mismatch : PreviewVerdict.Inconclusive;

        return new PreviewComparison(verdict, best, bestOffset);
    }
}

using Wondarr.Core.Verification;
using FluentAssertions;
using Xunit;

namespace Wondarr.Core.Tests.Verification;

/// <summary>Finding a 30 s Chromaprint clip inside a whole track (MATCHING_ENGINE.md §6.5).</summary>
public sealed class PreviewMatcherTests
{
    private static readonly uint[] Track = Random32(7, 900);

    [Fact]
    public void An_exact_slice_matches_at_its_offset()
    {
        var result = PreviewMatcher.Compare(Track[300..520], Track);

        result.Verdict.Should().Be(PreviewVerdict.Match);
        result.ErrorRate.Should().Be(0);
        result.Offset.Should().Be(300);
    }

    [Fact]
    public void A_slice_is_found_wherever_it_sits()
    {
        foreach (var start in new[] { 0, 1, 137, 680 })
        {
            PreviewMatcher.Compare(Track[start..(start + 220)], Track).Offset.Should().Be(start);
        }
    }

    [Fact]
    public void Eight_percent_noise_still_matches()
    {
        var result = PreviewMatcher.Compare(Noisy(Track[100..320], 0.08), Track);

        result.Verdict.Should().Be(PreviewVerdict.Match);
        result.Offset.Should().Be(100);
    }

    [Fact]
    public void Twenty_seven_percent_noise_is_inconclusive()
    {
        var result = PreviewMatcher.Compare(Noisy(Track[100..320], 0.27), Track);

        result.Verdict.Should().Be(PreviewVerdict.Inconclusive);
    }

    [Fact]
    public void An_unrelated_clip_is_a_mismatch()
    {
        var result = PreviewMatcher.Compare(Random32(8, 220), Track);

        result.Verdict.Should().Be(PreviewVerdict.Mismatch);
        result.ErrorRate.Should().BeGreaterThan(0.4);
    }

    [Fact]
    public void A_clip_overhanging_the_end_by_less_than_ten_percent_is_scored_on_what_overlaps()
    {
        // The last 10 of the clip's 220 items are past the end of the track: 4.5 % of it.
        var result = PreviewMatcher.Compare(Track[190..410], Track[..400]);

        result.Verdict.Should().Be(PreviewVerdict.Match);
        result.Offset.Should().Be(190);
    }

    [Fact]
    public void A_clip_overhanging_the_start_by_less_than_ten_percent_matches()
    {
        var clip = Random32(10, 15).Concat(Track[..205]).ToArray();

        var result = PreviewMatcher.Compare(clip, Track);

        result.Verdict.Should().Be(PreviewVerdict.Match);
        result.Offset.Should().Be(-15);
    }

    [Fact]
    public void A_clip_hanging_over_by_more_than_ten_percent_is_not_matched_there()
    {
        var track = Track[..400];

        // 40 of 220 items fall off the end: past the 22 allowed, so the true offset is never tried.
        var result = PreviewMatcher.Compare(Track[220..440], track);

        result.Verdict.Should().NotBe(PreviewVerdict.Match);
    }

    [Fact]
    public void A_clip_shorter_than_eighty_items_is_inconclusive()
    {
        PreviewMatcher.Compare(Track[10..89], Track).Verdict.Should().Be(PreviewVerdict.Inconclusive);
        PreviewMatcher.Compare(Track[10..90], Track).Verdict.Should().Be(PreviewVerdict.Match);
    }

    [Fact]
    public void A_track_shorter_than_the_clip_is_inconclusive()
    {
        PreviewMatcher.Compare(Track[..220], Track[..219]).Verdict.Should().Be(PreviewVerdict.Inconclusive);
    }

    [Fact]
    public void A_silent_clip_is_inconclusive_even_against_silence()
    {
        var silence = new uint[220];

        PreviewMatcher.Compare(silence, Track).Verdict.Should().Be(PreviewVerdict.Inconclusive);
        PreviewMatcher.Compare(silence, new uint[600]).Verdict.Should().Be(PreviewVerdict.Inconclusive);
    }

    [Fact]
    public void A_clip_with_few_distinct_items_is_inconclusive()
    {
        var steady = Enumerable.Range(0, 220).Select(i => (uint)(i % 50)).ToArray();

        PreviewMatcher.Compare(steady, steady.Concat(steady).ToArray()).Verdict.Should().Be(PreviewVerdict.Inconclusive);
    }

    [Theory]
    [InlineData(0.20, PreviewVerdict.Match)]
    [InlineData(0.21, PreviewVerdict.Inconclusive)]
    [InlineData(0.34, PreviewVerdict.Inconclusive)]
    [InlineData(0.35, PreviewVerdict.Mismatch)]
    public void The_thresholds_are_inclusive(double share, PreviewVerdict expected)
    {
        // A clip of 100 items, 3200 bits: flip exactly share * 3200 of them, spread over the items.
        var clip = Random32(11, 100);
        var track = Random32(12, 100);
        var flips = (int)Math.Round(share * 3200);

        // Against a track that is the clip with the flips applied, there is no better alignment than 0
        // offset because everything else is random.
        var flipped = clip.ToArray();
        for (var i = 0; i < flips; i++)
        {
            flipped[i % 100] ^= 1u << (i / 100);
        }

        var result = PreviewMatcher.Compare(clip, flipped.Concat(track).ToArray());

        result.ErrorRate.Should().BeApproximately(share, 0.0005);
        result.Verdict.Should().Be(expected);
    }

    private static uint[] Random32(int seed, int count)
    {
        var random = new Random(seed);

        return [.. Enumerable.Range(0, count).Select(_ => unchecked((uint)random.NextInt64(0, 1L << 32)))];
    }

    private static uint[] Noisy(uint[] items, double rate)
    {
        var random = new Random(99);

        return [.. items.Select(item =>
        {
            for (var bit = 0; bit < 32; bit++)
            {
                if (random.NextDouble() < rate)
                {
                    item ^= 1u << bit;
                }
            }

            return item;
        })];
    }
}

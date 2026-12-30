using FluentAssertions;
using Wondarr.Core.Blocklisting;
using Wondarr.Core.Decisions;
using Wondarr.Core.Domain;
using Wondarr.Core.Sources;
using Xunit;

namespace Wondarr.Core.Tests.Decisions;

/// <summary>The order of <c>search.best_quality_first</c> (MATCHING_ENGINE §6.3): quality before the score.</summary>
public class BestQualityFirstTests
{
    private const long Mp3 = 29;
    private const long Flac = 36;

    private static readonly DecisionEngine Engine = new();

    private static readonly CandidateAvailability FreeSlot = new(true, 0, 2_000_000);
    private static readonly CandidateAvailability LongQueue = new(false, 50, 100_000);

    [Theory]
    [InlineData(false, Mp3)]
    [InlineData(true, Flac)]
    public void A_better_file_with_a_long_queue_wins_over_a_poorer_one_ready_now_only_with_the_setting(
        bool bestQualityFirst,
        long expected)
    {
        var context = Context(SeedData.LosslessProfileId) with { BestQualityFirst = bestQualityFirst };

        var decisions = Engine.Evaluate(
            context,
            [Candidate(@"Prince\Kiss.mp3", Mp3, FreeSlot), Candidate(@"Prince\Kiss.flac", Flac, LongQueue)]);

        decisions.Count(decision => decision.Accepted).Should().Be(2);
        decisions[0].Candidate.QualityId.Should().Be(expected);
    }

    [Fact]
    public void Above_the_cutoff_the_score_still_decides()
    {
        // The Standard profile's cutoff is a 320 kbps MP3, so a FLAC is no better for this song.
        var decisions = Engine.Evaluate(
            Context(SeedData.StandardProfileId) with { BestQualityFirst = true },
            [Candidate(@"Prince\Kiss.flac", Flac, LongQueue), Candidate(@"Prince\Kiss.mp3", Mp3, FreeSlot)]);

        decisions.Count(decision => decision.Accepted).Should().Be(2);
        decisions[0].Candidate.QualityId.Should().Be(Mp3);
    }

    [Fact]
    public void A_rejected_file_never_ranks_above_an_accepted_one()
    {
        var decisions = Engine.Evaluate(
            Context(SeedData.LosslessProfileId) with { BestQualityFirst = true },
            [Candidate(@"Prince\Kiss (Live).flac", Flac, FreeSlot), Candidate(@"Prince\Kiss.mp3", Mp3, FreeSlot)]);

        decisions.Select(decision => decision.Accepted).Should().Equal(true, false);
        decisions[0].Candidate.QualityId.Should().Be(Mp3);
    }

    [Theory]
    [InlineData("Kiss", "Parade", @"Prince\Kiss (Reprise).flac", Mp3)]
    [InlineData("Kiss", "Parade", @"Prince\Live\Kiss.flac", Mp3)]
    [InlineData("Kiss", "Parade", @"Prince\Kiss (From Parade).flac", Flac)]
    [InlineData("Kiss", "Parade", @"Prince\Kiss [Parade].flac", Flac)]
    [InlineData("Kiss", "Purple Rain", @"Prince\Kiss (Rain).flac", Mp3)]
    [InlineData("Kiss", null, @"Prince\Kiss (***).flac", Mp3)]
    [InlineData("Kiss (On My List)", null, @"Prince\Kiss (On My List).flac", Flac)]
    [InlineData("Kiss", null, @"Prince\Kiss (From Parade).flac", Mp3)]
    public void A_file_that_may_be_another_version_comes_after_a_poorer_one_that_is_not(
        string title,
        string? album,
        string flac,
        long expected)
    {
        var context = Context(SeedData.LosslessProfileId) with
        {
            SongTitle = title,
            AlbumTitle = album,
            BestQualityFirst = true,
        };

        var decisions = Engine.Evaluate(
            context,
            [Candidate(flac, Flac, FreeSlot), Candidate(@"Prince\Kiss.mp3", Mp3, LongQueue)]);

        decisions.Count(decision => decision.Accepted).Should().Be(2);
        decisions[0].Candidate.QualityId.Should().Be(expected);
    }

    private static DecisionContext Context(long profileId) => new()
    {
        SongTitle = "Kiss",
        MainArtists = ["Prince"],
        SongDurationMs = 226_000,
        AlbumTitle = "Parade",
        Profile = SeedData.QualityProfiles.Single(profile => profile.Id == profileId),
        Qualities = SeedData.Qualities.ToDictionary(quality => quality.Id, quality => quality),
    };

    private static Candidate Candidate(string remotePath, long qualityId, CandidateAvailability availability) => new()
    {
        SourceType = SourceTypes.Soulseek,
        BlocklistKey = BlocklistKeys.Soulseek("peer", remotePath),
        DisplayName = remotePath,
        RemotePath = remotePath,
        Provider = "peer",
        QualityId = qualityId,
        Extension = qualityId == Flac ? "flac" : "mp3",
        DurationMs = 226_000,
        SizeBytes = qualityId == Flac ? 27_000_000 : 9_040_000,
        Availability = availability,
        Parsed = SoulseekFilenameParser.Parse(remotePath).Parsed,
    };
}

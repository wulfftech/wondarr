using System.Buffers.Binary;
using System.Text;
using ATL;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Wondarr.Core.Tagging;
using Xunit;

namespace Wondarr.Core.Tests.Tagging;

/// <summary>The ReplayGain track tags: their text, their keys per format, and the in-place update.</summary>
public sealed class TagWriterReplayGainTests
{
    private static TagWriter Writer => new(NullLogger<TagWriter>.Instance);

    private static TagSet Basic => new()
    {
        Title = "Get Lucky",
        Artist = "Daft Punk",
        AlbumArtist = "Daft Punk",
        Album = "Random Access Memories",
        TrackNumber = 8,
        Date = "2013-05-17",
        FrontCover = TestMedia.CoverJpeg,
        Lyrics = "Like the legend of the phoenix",
    };

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task Writes_the_track_gain_and_peak_and_reads_them_back(string fixture)
    {
        using var media = new TestMedia();
        var path = media.Copy(fixture);

        var result = await Writer.WriteAsync(
            path,
            Basic with { ReplayGainTrackGainDb = -8.52, ReplayGainTrackPeak = 1.047129 },
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.Written["ReplayGainTrackGain"].Should().Be("-8.52 dB");
        result.Written["ReplayGainTrackPeak"].Should().Be("1.047129");
        AssertKeys(path, fixture, "-8.52 dB", "1.047129");
    }

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task A_positive_gain_carries_its_sign(string fixture)
    {
        using var media = new TestMedia();
        var path = media.Copy(fixture);

        var result = await Writer.WriteAsync(
            path,
            Basic with { ReplayGainTrackGainDb = 1.3, ReplayGainTrackPeak = 0.5 },
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        AssertKeys(path, fixture, "+1.30 dB", "0.500000");
    }

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task Without_values_no_replaygain_field_is_written(string fixture)
    {
        using var media = new TestMedia();
        var path = media.Copy(fixture);

        var result = await Writer.WriteAsync(path, Basic, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.Written.Keys.Should().NotContain(key => key.StartsWith("ReplayGain", StringComparison.Ordinal));
        Encoding.Latin1.GetString(TestMedia.Bytes(path)).Should().NotContain("REPLAYGAIN");
    }

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task Updating_in_place_adds_the_two_tags_and_keeps_everything_else(string fixture)
    {
        using var media = new TestMedia();
        var path = media.Copy(fixture);
        (await Writer.WriteAsync(path, Basic, CancellationToken.None)).Success.Should().BeTrue();

        var result = await Writer.WriteReplayGainAsync(path, -8.52, 1.047129, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        AssertKeys(path, fixture, "-8.52 dB", "1.047129");
        var read = new Track(path);
        read.Title.Should().Be("Get Lucky");
        read.Artist.Should().Be("Daft Punk");
        read.Album.Should().Be("Random Access Memories");
        read.TrackNumber.Should().Be(8);
        read.EmbeddedPictures.Should().HaveCount(1, "the cover survives");
        read.Lyrics.Should().ContainSingle().Which.UnsynchronizedLyrics.Should().Contain("phoenix");
        media.TempFilesLeftBehind().Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task Updating_in_place_replaces_a_lower_case_pair_and_keeps_the_duration(string fixture)
    {
        using var media = new TestMedia();
        var path = media.Copy(fixture);
        (await Writer.WriteAsync(path, Basic, CancellationToken.None)).Success.Should().BeTrue();

        // Picard writes the keys in lower case.
        var picard = new Track(path);
        picard.AdditionalFields["replaygain_track_gain"] = "+0.50 dB";
        picard.AdditionalFields["replaygain_track_peak"] = "0.900000";
        picard.Save().Should().BeTrue();
        var durationBefore = new Track(path).DurationMs;

        var result = await Writer.WriteReplayGainAsync(path, -8.52, 1.047129, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        var read = new Track(path);
        read.DurationMs.Should().Be(durationBefore);
        read.AdditionalFields.Keys
            .Count(key => string.Equals(key, "REPLAYGAIN_TRACK_GAIN", StringComparison.OrdinalIgnoreCase))
            .Should().Be(1, "no duplicate stays beside the new field");
        read.AdditionalFields.Keys.Should().Contain(key => key == "REPLAYGAIN_TRACK_GAIN", "the old lower-case field is gone");
        read.AdditionalFields.Keys
            .Count(key => string.Equals(key, "REPLAYGAIN_TRACK_PEAK", StringComparison.OrdinalIgnoreCase))
            .Should().Be(1);
        AssertKeys(path, fixture, "-8.52 dB", "1.047129");
        Encoding.Latin1.GetString(TestMedia.Bytes(path)).Should().NotContain("+0.50 dB");
    }

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task Updating_a_file_without_a_title_does_not_give_it_one(string fixture)
    {
        using var media = new TestMedia();
        var path = media.Copy(fixture);

        var result = await Writer.WriteReplayGainAsync(path, -8.52, 1.047129, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        AssertKeys(path, fixture, "-8.52 dB", "1.047129");
        new Track(path, new ReadWriteOptions { UseFileNameWhenNoTitle = false }).Title.Should().BeNullOrEmpty();
        Encoding.Latin1.GetString(TestMedia.Bytes(path)).Should().NotContain(".wondarr-tag-");
    }

    [Fact]
    public async Task Updating_an_m4a_with_several_artist_values_joins_them_with_a_semicolon()
    {
        using var media = new TestMedia();
        var path = media.Copy("tone-256.m4a");
        await WriteTwoArtistValuesAsync(path, "Daft Punk", "Pharrell Williams");
        new Track(path, new ReadWriteOptions { DisplayValueSeparator = '|' }).Artist
            .Should().Be("Daft Punk|Pharrell Williams", "the file holds two values");

        var result = await Writer.WriteReplayGainAsync(path, -8.52, 1.047129, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        new Track(path).Artist.Should().Be("Daft Punk;Pharrell Williams");
    }

    [Fact]
    public async Task Updating_a_file_that_is_not_audio_fails_and_leaves_it_alone()
    {
        using var media = new TestMedia();
        var path = Path.Combine(media.TempDirectory, "noise.mp3");
        await File.WriteAllBytesAsync(path, new byte[256]);

        var result = await Writer.WriteReplayGainAsync(path, -1, 1, CancellationToken.None);

        result.Success.Should().BeFalse();
        TestMedia.Bytes(path).Should().Equal(new byte[256]);
        media.TempFilesLeftBehind().Should().BeEmpty();
    }

    /// <summary>
    /// Gives an M4A one artist atom with two values, as other taggers write it. ATL writes only one, so its
    /// value is cut in two: a 16-byte filler between the names becomes the header of a second data atom.
    /// </summary>
    private static async Task WriteTwoArtistValuesAsync(string path, string first, string second)
    {
        const int HeaderLength = 16;
        var value = first + new string('#', HeaderLength) + second;
        (await Writer.WriteAsync(path, Basic with { Artist = value }, CancellationToken.None)).Success.Should().BeTrue();

        var bytes = TestMedia.Bytes(path);
        var text = bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(value));
        var firstHeader = bytes.AsSpan(text - HeaderLength, HeaderLength);
        var secondHeader = bytes.AsSpan(text + first.Length, HeaderLength);
        firstHeader.CopyTo(secondHeader);
        BinaryPrimitives.WriteInt32BigEndian(firstHeader, HeaderLength + first.Length);
        BinaryPrimitives.WriteInt32BigEndian(secondHeader, HeaderLength + second.Length);
        await File.WriteAllBytesAsync(path, bytes);
    }

    private static string? Field(Track track, string key) =>
        track.AdditionalFields
            .Where(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Value)
            .FirstOrDefault();

    private static void AssertKeys(string path, string fixture, string gain, string peak)
    {
        var read = new Track(path);

        // Keys are matched ignoring case: ReplayGain field names are case-insensitive.
        Field(read, "REPLAYGAIN_TRACK_GAIN").Should().Be(gain);
        Field(read, "REPLAYGAIN_TRACK_PEAK").Should().Be(peak);

        var raw = Encoding.Latin1.GetString(TestMedia.Bytes(path));

        if (fixture.EndsWith(".mp3", StringComparison.Ordinal))
        {
            // ID3v2: a TXXX frame whose description is the key.
            var frames = TestMedia.Id3Frames(path);
            frames.Should().Contain(frame => frame.Id == "TXXX" && frame.Text.Contains("REPLAYGAIN_TRACK_GAIN", StringComparison.OrdinalIgnoreCase) && frame.Text.Contains(gain, StringComparison.Ordinal));
            frames.Should().Contain(frame => frame.Id == "TXXX" && frame.Text.Contains("REPLAYGAIN_TRACK_PEAK", StringComparison.OrdinalIgnoreCase) && frame.Text.Contains(peak, StringComparison.Ordinal));
        }
        else if (fixture.EndsWith(".m4a", StringComparison.Ordinal))
        {
            // MP4: the freeform atom ----:com.apple.iTunes:<name>.
            raw.Should().Contain("com.apple.iTunes").And.Contain("REPLAYGAIN_TRACK_GAIN").And.Contain("REPLAYGAIN_TRACK_PEAK");
            raw.Should().Contain(gain).And.Contain(peak);
        }
        else
        {
            // Vorbis comments (FLAC, Opus): KEY=value.
            raw.Should().Contain("REPLAYGAIN_TRACK_GAIN=" + gain).And.Contain("REPLAYGAIN_TRACK_PEAK=" + peak);
        }
    }
}

using System.Globalization;
using System.Text;
using ATL;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Wondarr.Core.Tagging;
using Xunit;
using Xunit.Abstractions;

namespace Wondarr.Core.Tests.Tagging;

/// <summary>Round-trips the whole §7.5 tag set through every supported format.</summary>
public sealed class TagWriterTests(ITestOutputHelper output)
{
    private const string ReleaseId = "5c5e0e3a-3f5d-4a1e-9a3e-2b0d4c6f7a81";
    private const string ReleaseTrackId = "0f0f7c4a-8b2d-4d6e-9f1a-6c3b5d7e9a02";
    private const string RecordingId = "1a5b7c9d-2e3f-4a5b-8c9d-0e1f2a3b4c5d";
    private const string ReleaseGroupId = "2b6c8d0e-3f4a-4b5c-9d0e-1f2a3b4c5d6e";
    private const string ArtistId = "3c7d9e1f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string AlbumArtistId = "4d8e0f2a-5b6c-4d7e-9f0a-1b2c3d4e5f60";
    private const string AcoustId = "6a1b2c3d-4e5f-4a6b-8c9d-0e1f2a3b4c5d";
    private const string Lyrics = "Like the legend of the phoenix";
    private static readonly string[] ArtistNames = ["Daft Punk", "Pharrell Williams", "Nile Rodgers"];

    private static TagWriter Writer => new(NullLogger<TagWriter>.Instance);

    private static TagSet GetLucky => new()
    {
        Title = "Get Lucky",
        Artist = "Daft Punk",
        Artists = ArtistNames,
        AlbumArtist = "Daft Punk",
        Album = "Random Access Memories",
        TrackNumber = 8,
        TrackTotal = 13,
        DiscNumber = 1,
        DiscTotal = 1,
        Date = "2013-05-17",
        OriginalDate = "2013-04-19",
        Isrc = "USQX91300108",
        MbRecordingId = RecordingId,
        MbReleaseTrackId = ReleaseTrackId,
        MbReleaseId = ReleaseId,
        MbReleaseGroupId = ReleaseGroupId,
        MbArtistId = ArtistId,
        MbAlbumArtistId = AlbumArtistId,
        ReleaseType = "album",
        ReleaseStatus = "official",
        AcoustId = AcoustId,
        FrontCover = TestMedia.CoverJpeg,
        Lyrics = Lyrics,
        Genre = "Electronic",
        Comment = "Imported by Wondarr from Soulseek",
    };

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task Writes_a_year_only_date_as_the_year(string fixture)
    {
        // Every pseudo-album ("Singles") carries a bare year; found on the first live run, where it
        // made every import fail its read-back.
        using var media = new TestMedia();
        var path = media.Copy(fixture);

        var result = await Writer.WriteAsync(path, GetLucky with { Date = "1991" }, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.Written["Date"].Should().Be("1991");
        if (fixture.EndsWith(".flac", StringComparison.Ordinal))
        {
            var raw = Encoding.Latin1.GetString(TestMedia.Bytes(path));
            raw.Should().Contain("DATE=1991").And.NotContain("DATE=1991-01-01");
        }
    }

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task Lyrics_with_surrounding_blank_lines_and_crlf_still_read_back(string fixture)
    {
        // LRCLIB hands out lyrics that start and end with a newline (seen live on 2026-09-30 for
        // "Oasis - Wonderwall"); ATL trims them when it reads a Vorbis comment back, so the read-back
        // failed and so did the FLAC import.
        using var media = new TestMedia();
        var path = media.Copy(fixture);
        var lyrics = "\nToday is gonna be the day\r\nThat they're gonna throw it back to you\n";

        var result = await Writer.WriteAsync(path, GetLucky with { Lyrics = lyrics }, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.Written["Lyrics"].Should().Be("Today is gonna be the day\nThat they're gonna throw it back to you");
    }

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task A_semicolon_in_the_title_artist_or_lyrics_is_kept(string fixture)
    {
        // ATL splits a multi-valued field on the character it is told to join with: with ';' there, a FLAC or
        // Opus file's text was cut, the read-back failed and the song was not imported.
        using var media = new TestMedia();
        var path = media.Copy(fixture);
        var tags = GetLucky with { Title = "Get Lucky; Stay", Artist = "Daft; Punk", Lyrics = "Get lucky; all night" };

        var result = await Writer.WriteAsync(path, tags, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.Written["Title"].Should().Be("Get Lucky; Stay");
        result.Written["Artist"].Should().Be("Daft; Punk");
        result.Written["Lyrics"].Should().Be("Get lucky; all night");
    }

    [Theory]
    [InlineData("tone.flac")]
    [InlineData("tone-160.opus")]
    public async Task Writes_the_vorbis_original_date_under_its_exact_field_name(string fixture)
    {
        using var media = new TestMedia();
        var path = media.Copy(fixture);

        var result = await Writer.WriteAsync(path, GetLucky, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        var raw = Encoding.Latin1.GetString(TestMedia.Bytes(path));
        raw.Should().Contain("ORIGINALDATE=2013-04-19").And.NotContain("ORIGINALDATE =");
    }

    [Theory]
    [InlineData("tone.flac")]
    [InlineData("tone-160.opus")]
    public async Task A_single_in_a_shared_singles_folder_carries_the_folders_date_and_its_own_original_date(string fixture)
    {
        using var media = new TestMedia();
        var path = media.Copy(fixture);

        var result = await Writer.WriteAsync(
            path,
            GetLucky with { Date = "1964", OriginalDate = "1965-02-01" },
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.Written["Date"].Should().Be("1964");
        result.Written["OriginalDate"].Should().Be("1965-02-01");
        Encoding.Latin1.GetString(TestMedia.Bytes(path)).Should().Contain("ORIGINALDATE=1965-02-01");
    }

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task Writes_a_year_and_month_date(string fixture)
    {
        using var media = new TestMedia();
        var path = media.Copy(fixture);

        var result = await Writer.WriteAsync(path, GetLucky with { Date = "1991-09" }, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.Written["Date"].Should().Be("1991-09");
    }

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task Writes_every_field_and_reads_every_field_back(string fixture)
    {
        using var media = new TestMedia();
        var path = media.Copy(fixture);
        var before = TestMedia.Probe(path);

        var result = await Writer.WriteAsync(path, GetLucky, CancellationToken.None);

        DumpOnFailure(result, path);
        result.Success.Should().BeTrue(result.Error);
        var read = new Track(path);
        var vorbis = IsVorbis(fixture);

        read.Title.Should().Be("Get Lucky");
        read.Artist.Should().Be("Daft Punk");
        read.AlbumArtist.Should().Be("Daft Punk");
        read.Album.Should().Be("Random Access Memories");
        read.TrackNumber.Should().Be(8);
        read.TrackTotal.Should().Be(13);
        read.DiscNumber.Should().Be(1);
        read.DiscTotal.Should().Be(1);
        read.Date.Should().Be(new DateTime(2013, 5, 17));
        read.ISRC.Should().Be("USQX91300108");
        read.Genre.Should().Be("Electronic");
        read.Comment.Should().Be("Imported by Wondarr from Soulseek");
        read.Lyrics.Should().ContainSingle().Which.UnsynchronizedLyrics.Should().Contain(Lyrics);

        Additional(read, "ARTISTS").Should().Be(string.Join(';', ArtistNames));
        Additional(read, vorbis ? "MUSICBRAINZ_TRACKID" : "MusicBrainz Track Id").Should().Be(RecordingId);
        Additional(read, vorbis ? "MUSICBRAINZ_RELEASETRACKID" : "MusicBrainz Release Track Id").Should().Be(ReleaseTrackId);
        Additional(read, vorbis ? "MUSICBRAINZ_ALBUMID" : "MusicBrainz Album Id").Should().Be(ReleaseId);
        Additional(read, vorbis ? "MUSICBRAINZ_RELEASEGROUPID" : "MusicBrainz Release Group Id").Should().Be(ReleaseGroupId);
        Additional(read, vorbis ? "MUSICBRAINZ_ARTISTID" : "MusicBrainz Artist Id").Should().Be(ArtistId);
        Additional(read, vorbis ? "MUSICBRAINZ_ALBUMARTISTID" : "MusicBrainz Album Artist Id").Should().Be(AlbumArtistId);
        Additional(read, vorbis ? "RELEASETYPE" : "MusicBrainz Album Type").Should().Be("album");
        Additional(read, vorbis ? "RELEASESTATUS" : "MusicBrainz Album Status").Should().Be("official");
        Additional(read, vorbis ? "ACOUSTID_ID" : "Acoustid Id").Should().Be(AcoustId);

        // The original date has no MP4 atom; ID3v2 keeps it in TDOR and Vorbis in ORIGINALDATE.
        if (vorbis)
        {
            // ATL cannot read the correctly spelled Vorbis field back (it maps only its own
            // "ORIGINALDATE " spelling); the raw bytes are checked below and in
            // Writes_the_vorbis_original_date_under_its_exact_field_name.
            result.Written["OriginalDate"].Should().Be("2013-04-19");
        }
        else if (fixture.EndsWith(".mp3", StringComparison.Ordinal))
        {
            read.OriginalReleaseDate.Should().Be(new DateTime(2013, 4, 19));
        }

        // The value must land in the frame/atom §7.5 names, not merely somewhere in the file.
        var raw = Encoding.Latin1.GetString(TestMedia.Bytes(path));
        if (vorbis)
        {
            raw.Should().Contain($"MUSICBRAINZ_ALBUMID={ReleaseId}");
            raw.Should().Contain("ARTISTS=Daft Punk");
            raw.Should().Contain("ARTISTS=Nile Rodgers");
            // ATL writes the Vorbis original-date field as "ORIGINALDATE " (its own date-precision quirk).
            raw.Should().Contain("ORIGINALDATE");
            raw.Should().Contain("2013-04-19");
            // FLAC has a native PICTURE metadata block; Opus has none, so its cover goes into a
            // METADATA_BLOCK_PICTURE Vorbis comment instead.
            raw.Should().Contain(
                fixture.EndsWith(".flac", StringComparison.Ordinal) ? "image/jpeg" : "METADATA_BLOCK_PICTURE",
                "the cover is embedded per the format's picture convention");
            raw.Should().Contain("RELEASETYPE=album");
        }
        else if (fixture.EndsWith(".m4a", StringComparison.Ordinal))
        {
            raw.Should().Contain("com.apple.iTunes");
            raw.Should().Contain("MusicBrainz Album Id");
            raw.Should().Contain("covr", "the cover is embedded as the MP4 covr atom");
        }

        read.EmbeddedPictures.Should().ContainSingle();
        read.EmbeddedPictures[0].PictureData.Should().Equal(TestMedia.CoverJpeg);
        if (!fixture.EndsWith(".m4a", StringComparison.Ordinal))
        {
            // MP4's covr atom has no picture type, so ATL reports the embedded cover as Generic there.
            read.EmbeddedPictures[0].PicType.Should().Be(PictureInfo.PIC_TYPE.Front);
        }

        result.Written["Album"].Should().Be("Random Access Memories");
        result.Written["TrackNumber"].Should().Be("8");
        result.Written["MbReleaseId"].Should().Be(ReleaseId);
        result.Written["Artists"].Should().Be(string.Join(';', ArtistNames));
        result.Written["FrontCover"].Should().Be(TestMedia.CoverJpeg.Length.ToString(CultureInfo.InvariantCulture));
        result.Written.Keys.Should().NotContain("Compilation");

        // Tagging must not touch the audio itself.
        var after = TestMedia.Probe(path);
        after.DurationMs.Should().BeApproximately(before.DurationMs, 50);
        after.Bitrate.Should().Be(before.Bitrate);
    }

    [Theory]
    [InlineData("tone-320.mp3")]
    [InlineData("tone.flac")]
    [InlineData("tone-256.m4a")]
    [InlineData("tone-160.opus")]
    public async Task Removes_stale_tags_from_the_source_file(string fixture)
    {
        using var media = new TestMedia();
        var path = media.Copy(fixture);
        var vorbis = IsVorbis(fixture);
        var albumIdKey = vorbis ? "MUSICBRAINZ_ALBUMID" : "MusicBrainz Album Id";

        var stale = new Track(path);
        stale.AdditionalFields[vorbis ? "REPLAYGAIN_TRACK_GAIN" : "REPLAYGAIN_TRACK_GAIN"] = "-3.40 dB";
        stale.AdditionalFields[albumIdKey] = "11111111-2222-3333-4444-555555555555";
        stale.EmbeddedPictures.Add(PictureInfo.fromBinaryData(
            TestMedia.CoverJpeg,
            PictureInfo.PIC_TYPE.Back,
            ATL.AudioData.MetaDataIOFactory.TagType.ANY,
            null,
            2));
        stale.Save().Should().BeTrue();

        (await Writer.WriteAsync(path, GetLucky, CancellationToken.None)).Success.Should().BeTrue();

        var read = new Track(path);
        Additional(read, "REPLAYGAIN_TRACK_GAIN").Should().BeNull();
        Additional(read, albumIdKey).Should().Be(ReleaseId);
        read.EmbeddedPictures.Should().ContainSingle("the stale back cover is replaced by the front cover");
        read.EmbeddedPictures[0].PictureData.Should().Equal(TestMedia.CoverJpeg);
    }

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task Keeps_the_files_own_plain_lyrics_and_cover_when_told_to_and_given_none(string fixture)
    {
        using var media = new TestMedia();
        var path = media.Copy(fixture);
        (await Writer.WriteAsync(path, GetLucky, CancellationToken.None)).Success.Should().BeTrue();

        var result = await Writer.WriteAsync(
            path,
            GetLucky with { Album = "Another Album", Lyrics = null, FrontCover = null, KeepEmbeddedFrom = path },
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.Written["Lyrics"].Should().Be(Lyrics);
        var read = new Track(path);
        read.Album.Should().Be("Another Album");
        read.Lyrics.Should().ContainSingle().Which.UnsynchronizedLyrics.Should().Be(Lyrics);
        read.EmbeddedPictures.Should().ContainSingle().Which.PictureData.Should().Equal(TestMedia.CoverJpeg);
    }

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task Keeps_the_synced_lyrics_of_another_file_of_any_format(string fixture)
    {
        // What a conversion does: the new file has nothing embedded, the original has. LRC text in the
        // lyrics field is what LRCGET and other tools embed; ATL reads it as timed phrases, not as text.
        using var media = new TestMedia();
        var original = media.Copy("tone.flac", "original.flac");
        var path = media.Copy(fixture);
        var track = new Track(original);
        var synced = new LyricsInfo();
        synced.Parse("[00:01.00]Like the legend\n[00:02.50]of the phoenix\n");
        track.Lyrics.Clear();
        track.Lyrics.Add(synced);
        track.Save().Should().BeTrue();

        var result = await Writer.WriteAsync(
            path,
            GetLucky with { Lyrics = null, KeepEmbeddedFrom = original },
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        var phrases = new Track(path).Lyrics.Should().ContainSingle().Subject.SynchronizedLyrics;
        phrases.Select(phrase => (phrase.TimestampStart, phrase.Text.Trim()))
            .Should().Equal((1000, "Like the legend"), (2500, "of the phoenix"));
    }

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task A_file_with_both_plain_and_synced_lyrics_can_be_refiled(string fixture)
    {
        using var media = new TestMedia();
        var original = media.Copy("tone-320.mp3", "original.mp3");
        var path = media.Copy(fixture);
        var track = new Track(original);
        var synced = new LyricsInfo();
        synced.Parse("[00:01.00]Like the legend\n[00:02.50]of the phoenix\n");
        track.Lyrics.Clear();
        track.Lyrics.Add(new LyricsInfo { UnsynchronizedLyrics = Lyrics });
        track.Lyrics.Add(synced);
        track.Save().Should().BeTrue();

        var result = await Writer.WriteAsync(
            path,
            GetLucky with { Lyrics = null, KeepEmbeddedFrom = original },
            CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        result.Written["Lyrics"].Should().Contain("Like the legend");
    }

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task New_lyrics_and_a_new_cover_win_over_the_ones_the_file_holds(string fixture)
    {
        using var media = new TestMedia();
        var path = media.Copy(fixture);
        var old = GetLucky with { Lyrics = "Old words", FrontCover = [.. TestMedia.CoverJpeg, 0, 0, 0] };
        (await Writer.WriteAsync(path, old, CancellationToken.None)).Success.Should().BeTrue();

        var result = await Writer.WriteAsync(path, GetLucky with { KeepEmbeddedFrom = path }, CancellationToken.None);

        result.Success.Should().BeTrue(result.Error);
        var read = new Track(path);
        read.Lyrics.Should().ContainSingle().Which.UnsynchronizedLyrics.Should().Be(Lyrics);
        read.EmbeddedPictures.Should().ContainSingle().Which.PictureData.Should().Equal(TestMedia.CoverJpeg);
    }

    [Theory]
    [InlineData("tone.flac")]
    [InlineData("tone-160.opus")]
    public async Task Keeps_the_vendor_string_that_names_the_encoder(string fixture)
    {
        using var media = new TestMedia();
        var path = media.Copy(fixture);
        var before = Additional(new Track(path), "VORBIS-VENDOR");
        before.Should().NotBeNullOrEmpty();

        (await Writer.WriteAsync(path, GetLucky, CancellationToken.None)).Success.Should().BeTrue();

        Additional(new Track(path), "VORBIS-VENDOR").Should().Be(before);
    }

    [Theory]
    [MemberData(nameof(TestMedia.Formats), MemberType = typeof(TestMedia))]
    public async Task Sets_the_compilation_flag_per_format(string fixture)
    {
        using var media = new TestMedia();
        var path = media.Copy(fixture);

        var result = await Writer.WriteAsync(path, GetLucky with { Compilation = true }, CancellationToken.None);
        result.Success.Should().BeTrue(result.Error);

        var read = new Track(path);
        var key = IsVorbis(fixture) ? "COMPILATION" : fixture.EndsWith(".mp3", StringComparison.Ordinal) ? "TCMP" : "cpil";
        Additional(read, key).Should().Be("1");
    }

    [Fact]
    public async Task Writes_id3v24_with_the_musicbrainz_frames()
    {
        using var media = new TestMedia();
        var path = media.Copy("tone-320.mp3");

        var result = await Writer.WriteAsync(path, GetLucky, CancellationToken.None);
        result.Success.Should().BeTrue(result.Error);

        var bytes = TestMedia.Bytes(path);
        bytes.Take(5).Should().Equal((byte)'I', (byte)'D', (byte)'3', 4, 0);

        var frames = TestMedia.Id3Frames(path);
        foreach (var frame in frames)
        {
            output.WriteLine($"{frame.Id}: {frame.Text}");
        }

        frames.Should().Contain(frame => frame.Id == "TXXX" && frame.Text.Contains("MusicBrainz Album Id", StringComparison.Ordinal));
        frames.Should().Contain(frame => frame.Id == "TXXX" && frame.Text.Contains("ARTISTS", StringComparison.Ordinal));
        // ATL 7.17 cannot write a UFID frame, so the recording id lives only in its TXXX frame.
        frames.Should().Contain(frame => frame.Id == "TXXX" && frame.Text.Contains("MusicBrainz Track Id", StringComparison.Ordinal));
        frames.Should().NotContain(frame => frame.Text.Contains("TXXX:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Writing_an_mp3_prints_nothing_to_the_console()
    {
        // ATL prints the stack trace of an exception it swallows. Removing MP3's native tag system, which
        // MP3 does not have, did that on every MP3 import in production.
        using var media = new TestMedia();
        var path = media.Copy("tone-320.mp3");
        var console = new StringWriter();
        var (previousOut, previousError) = (Console.Out, Console.Error);
        Console.SetOut(console);
        Console.SetError(console);

        try
        {
            var result = await Writer.WriteAsync(path, GetLucky, CancellationToken.None);
            result.Success.Should().BeTrue(result.Error);
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }

        console.ToString().Should().NotContain("not implemented");
    }

    private void DumpOnFailure(TagWriteResult result, string path)
    {
        if (result.Success)
        {
            return;
        }

        output.WriteLine($"write failed: {result.Error}");
        output.WriteLine(Encoding.Latin1.GetString(TestMedia.Bytes(path)));
    }

    private static string? Additional(Track track, string key) =>
        track.AdditionalFields.TryGetValue(key, out var value) ? value : null;

    private static bool IsVorbis(string fixture) =>
        fixture.EndsWith(".flac", StringComparison.Ordinal) || fixture.EndsWith(".opus", StringComparison.Ordinal);
}

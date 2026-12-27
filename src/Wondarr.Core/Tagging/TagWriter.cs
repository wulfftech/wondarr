using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using ATL;
using ATL.AudioData;
using Microsoft.Extensions.Logging;

namespace Wondarr.Core.Tagging;

/// <summary>
/// Writes the Plex-safe tag set of LIBRARY_OUTPUT §7.5 into an audio file.
/// </summary>
public interface ITagWriter
{
    /// <summary>
    /// Replaces every tag of the file at <paramref name="path"/> with <paramref name="tags"/>.
    /// </summary>
    /// <param name="path">Absolute path of the audio file to tag.</param>
    /// <param name="tags">The tags to write.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The outcome; a failure never throws and never modifies <paramref name="path"/>.</returns>
    Task<TagWriteResult> WriteAsync(string path, TagSet tags, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets only the ReplayGain track gain and peak of the file at <paramref name="path"/>, leaving
    /// every other tag, the cover and the lyrics as they are. Written through the same temporary copy
    /// and verified read-back as <see cref="WriteAsync"/>.
    /// </summary>
    /// <param name="path">Absolute path of the audio file to tag.</param>
    /// <param name="gainDb">The track gain in dB.</param>
    /// <param name="peak">The true peak as a linear value.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The outcome; a failure never throws and never modifies <paramref name="path"/>.</returns>
    Task<TagWriteResult> WriteReplayGainAsync(
        string path,
        double gainDb,
        double peak,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The outcome of a tag write.
/// </summary>
/// <param name="Success">True when the file was tagged, verified and swapped in.</param>
/// <param name="Error">A short failure reason; <see langword="null"/> on success.</param>
/// <param name="Written">
/// The logical field names mapped to the values read back from the file, for <c>song_file.tags_written</c>.
/// </param>
public sealed record TagWriteResult(bool Success, string? Error, IReadOnlyDictionary<string, string> Written);

/// <summary>
/// Tags a file safely: the tags are written to a temporary copy beside it, read back and compared,
/// and only then atomically swapped in, so a crash or a failed write never leaves a half-tagged file.
/// </summary>
public sealed partial class TagWriter(ILogger<TagWriter> logger) : ITagWriter
{
    private const string TempPrefix = ".wondarr-tag-";

    private static readonly IReadOnlyDictionary<string, string> EmptyWritten =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// The character ATL joins and splits a multi-valued field with: the unit separator, which titles, names
    /// and lyrics do not hold. With ';' here a FLAC or Opus file's text is cut at the first semicolon.
    /// </summary>
    private const char ValueSeparator = '\u001f';

    /// <summary>ATL's key for the vendor string of a Vorbis comment block, which names the encoder.</summary>
    private const string VorbisVendorKey = "VORBIS-VENDOR";

    /// <inheritdoc />
    public async Task<TagWriteResult> WriteAsync(
        string path,
        TagSet tags,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(tags);

        cancellationToken.ThrowIfCancellationRequested();

        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(directory))
        {
            return Failure("the file has no parent directory to hold the temporary copy");
        }

        // The copy lives beside the file on purpose: File.Move is only atomic within one volume.
        var tempPath = Path.Combine(
            directory,
            TempPrefix + Guid.NewGuid().ToString("N") + Path.GetExtension(path));

        try
        {
            File.Copy(path, tempPath, overwrite: false);

            var (complete, keptLyrics) = KeepEmbedded(tags);

            ReplaceTags(OpenTrack(tempPath), complete, keptLyrics);

            var written = ReadBack(tempPath, complete, keptLyrics);

            File.Move(tempPath, path, overwrite: true);

            LogTagged(written.Count);
            return new TagWriteResult(true, null, written);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogFailed(ex);
            return Failure($"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            DeleteTemp(tempPath);
        }
    }

    /// <inheritdoc />
    public async Task<TagWriteResult> WriteReplayGainAsync(
        string path,
        double gainDb,
        double peak,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        cancellationToken.ThrowIfCancellationRequested();

        var gain = FormatGain(gainDb);
        var peakText = FormatPeak(peak);

        if (gain is null || peakText is null)
        {
            return Failure("the ReplayGain values are not finite numbers");
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (string.IsNullOrEmpty(directory))
        {
            return Failure("the file has no parent directory to hold the temporary copy");
        }

        var tempPath = Path.Combine(
            directory,
            TempPrefix + Guid.NewGuid().ToString("N") + Path.GetExtension(path));

        try
        {
            File.Copy(path, tempPath, overwrite: false);

            var keys = KeysFor(tempPath);
            var track = OpenTrack(tempPath);

            if (track.DurationMs <= 0)
            {
                throw new InvalidOperationException("The file is not readable audio.");
            }

            // Picard writes the keys in lower case, and ATL matches keys case-insensitively but keeps
            // the casing it read: setting the upper-case key would rewrite the lower-case field. So an
            // old pair in another casing is deleted first (removed, not emptied: ATL 8 keeps an emptied
            // field) and the file reloaded, and the new pair is then written under the exact keys.
            var stale = track.AdditionalFields.Keys
                .Where(key => (string.Equals(key, keys.ReplayGainTrackGain, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(key, keys.ReplayGainTrackGain, StringComparison.Ordinal))
                    || (string.Equals(key, keys.ReplayGainTrackPeak, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(key, keys.ReplayGainTrackPeak, StringComparison.Ordinal)))
                .ToList();

            if (stale.Count > 0)
            {
                foreach (var key in stale)
                {
                    track.AdditionalFields.Remove(key);
                }

                if (!track.Save())
                {
                    throw new InvalidOperationException("ATL refused to save the tag.");
                }

                track = OpenTrack(tempPath);
            }

            // Save() rewrites the tag it loaded, so everything else the file carries stays as it is.
            track.AdditionalFields[keys.ReplayGainTrackGain] = gain;
            track.AdditionalFields[keys.ReplayGainTrackPeak] = peakText;

            if (!track.Save())
            {
                throw new InvalidOperationException("ATL refused to save the tag.");
            }

            var reread = OpenTrack(tempPath);
            var written = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ReplayGainTrackGain"] = gain,
                ["ReplayGainTrackPeak"] = peakText,
            };

            if (GetAdditional(reread, keys.ReplayGainTrackGain) != gain
                || GetAdditional(reread, keys.ReplayGainTrackPeak) != peakText)
            {
                throw new InvalidOperationException("Tag read-back verification failed for: ReplayGain.");
            }

            File.Move(tempPath, path, overwrite: true);

            LogTagged(written.Count);
            return new TagWriteResult(true, null, written);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogFailed(ex);
            return Failure($"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            DeleteTemp(tempPath);
        }
    }

    /// <summary>
    /// Opens a file with the options every write depends on; a <see cref="Track"/> keeps them for its own
    /// <c>Save</c> and <c>Remove</c>. ID3v2.4 because its text frames are UTF-8; no title from the file name
    /// because a save would write the temporary copy's name into a file that has no title.
    /// </summary>
    private static Track OpenTrack(string path) =>
        new(path, new ReadWriteOptions
        {
            ID3v2_tagSubVersion = 4,
            DisplayValueSeparator = KeysForExtension(Path.GetExtension(path))?.ArtistsSeparator ?? ValueSeparator,
            UseFileNameWhenNoTitle = false,
        });

    /// <summary>
    /// What <see cref="TagSet.KeepEmbeddedFrom"/> holds of the lyrics and the cover the set itself does not
    /// carry: the set with the cover filled in, and the lyrics entries as ATL read them. The entries are kept
    /// whole, not as text, because a file may hold synced lyrics next to or instead of the plain ones.
    /// </summary>
    private static (TagSet Tags, IReadOnlyList<LyricsInfo> KeptLyrics) KeepEmbedded(TagSet tags)
    {
        if (tags.KeepEmbeddedFrom is not { } path)
        {
            return (tags, []);
        }

        var source = OpenTrack(path);

        if (tags.FrontCover is not { Length: > 0 })
        {
            var picture = source.EmbeddedPictures.FirstOrDefault(entry => entry.PicType == PictureInfo.PIC_TYPE.Front)
                ?? source.EmbeddedPictures.FirstOrDefault();

            tags = tags with { FrontCover = picture?.PictureData };
        }

        return Has(tags.Lyrics)
            ? (tags, [])
            : (tags, [.. source.Lyrics.Where(entry => LyricsText([entry]) is not null).Select(entry => new LyricsInfo(entry))]);
    }

    /// <summary>
    /// Reads every field back from the tagged copy and compares it with what was asked for; throws when
    /// a field did not land, so the caller can fall back to the untouched original.
    /// </summary>
    private static Dictionary<string, string> ReadBack(string tempPath, TagSet tags, IReadOnlyList<LyricsInfo> keptLyrics)
    {
        var keys = KeysFor(tempPath);
        var expected = ExpectedFields(tags, keys);

        if (keptLyrics.Count > 0)
        {
            AddString(expected, "Lyrics", LyricsText(keptLyrics));
        }

        var actual = ReadFields(tempPath, keys);

        var mismatched = expected
            .Where(pair => !actual.TryGetValue(pair.Key, out var value) || !SameValue(pair.Key, pair.Value, value))
            .Select(pair => pair.Key)
            .ToList();

        if (mismatched.Count > 0)
        {
            throw new InvalidOperationException(
                "Tag read-back verification failed for: " + string.Join(", ", mismatched) + ".");
        }

        // The file row and the API keep the artists as one readable line, whatever split them in the file.
        if (tags.Artists.Count > 0)
        {
            expected["Artists"] = string.Join(';', tags.Artists);
        }

        return expected;
    }

    private static void ReplaceTags(Track track, TagSet tags, IReadOnlyList<LyricsInfo> keptLyrics)
    {
        // Replaces rather than merges (§7.5): anything the source carried - another album's MBIDs,
        // ReplayGain, an old cover - must not survive into the library copy. ENCODER/ENCODED_BY is
        // the documented exception, so it is read before the strip and written back after.
        if (track.DurationMs <= 0)
        {
            // ATL tags any byte sequence it is handed, so an unreadable file must be caught here:
            // tagging it would "succeed" and hand the library a file no player can use.
            throw new InvalidOperationException("The file is not readable audio.");
        }

        var encoder = track.Encoder;
        var encodedBy = track.EncodedBy;
        var vendor = GetAdditional(track, VorbisVendorKey);

        foreach (var tagType in StrippableTagTypes)
        {
            // MP3 and raw AAC have no tag system of their own. ATL's stand-in for it throws on removal and,
            // although ATL carries on, prints the stack trace to the console on every import.
            if (tagType == MetaDataIOFactory.TagType.NATIVE && !HasNativeTagSystem(track.Path))
            {
                continue;
            }

            // False just means the file carried no tag of that system; a failed removal throws.
            track.Remove(tagType);
        }

        var keys = KeysFor(path: track.Path);

        if (Has(tags.Title))
        {
            track.Title = tags.Title;
        }

        if (Has(tags.Artist))
        {
            track.Artist = tags.Artist;
        }

        if (Has(tags.AlbumArtist))
        {
            track.AlbumArtist = tags.AlbumArtist;
        }

        if (Has(tags.Album))
        {
            track.Album = tags.Album;
        }

        if (tags.TrackNumber is { } trackNumber)
        {
            track.TrackNumber = trackNumber;
        }

        if (tags.TrackTotal is { } trackTotal)
        {
            track.TrackTotal = trackTotal;
        }

        if (tags.DiscNumber is { } discNumber)
        {
            track.DiscNumber = discNumber;
        }

        if (tags.DiscTotal is { } discTotal)
        {
            track.DiscTotal = discTotal;
        }

        if (TryParseDate(tags.Date, out var date))
        {
            // A year-only date (every pseudo-album has one) goes in as the year, so the file says
            // "1991" rather than a made-up "1991-01-01".
            if (tags.Date!.Trim().Length == 4)
            {
                track.Year = date.Year;
            }
            else
            {
                track.Date = date;
            }
        }

        if (TryParseDate(tags.OriginalDate, out var originalDate))
        {
            if (keys.OriginalDate is { } originalDateKey)
            {
                // Written as the literal string: ATL's date property would also normalize the
                // precision (and spells the Vorbis field with a trailing space).
                track.AdditionalFields[originalDateKey] = tags.OriginalDate;
            }
            else if (keys.OriginalDateViaProperty)
            {
                track.OriginalReleaseDate = originalDate;
            }
        }

        if (Has(tags.Isrc))
        {
            track.ISRC = tags.Isrc;
        }

        if (Has(tags.Genre))
        {
            track.Genre = tags.Genre;
        }

        if (Has(tags.Comment))
        {
            track.Comment = tags.Comment;
        }

        if (NormalizedLyrics(tags.Lyrics) is { } lyrics)
        {
            track.Lyrics.Clear();
            track.Lyrics.Add(new LyricsInfo
            {
                ContentType = LyricsInfo.LyricsType.LYRICS,
                Format = LyricsInfo.LyricsFormat.UNSYNCHRONIZED,
                UnsynchronizedLyrics = lyrics,
            });
        }
        else if (keptLyrics.Count > 0)
        {
            track.Lyrics.Clear();

            foreach (var entry in keptLyrics)
            {
                track.Lyrics.Add(entry);
            }
        }

        if (Has(encoder))
        {
            track.Encoder = encoder;
        }

        if (Has(encodedBy))
        {
            track.EncodedBy = encodedBy;
        }

        // ATL 8 empties an Opus file's vendor string with the rest of the comment block.
        WriteAdditional(track, VorbisVendorKey, vendor);

        if (tags.Artists.Count > 0)
        {
            track.AdditionalFields[keys.Artists] = string.Join(keys.ArtistsSeparator, tags.Artists);
        }

        // ATL 7.17 has no UFID support: an "UFID:http://musicbrainz.org" key becomes a TXXX frame whose
// description is that literal string, which is worse than not writing UFID at all. The recording id
// therefore lands in the TXXX frame Picard reads (see the done-report of task P2-06).
        WriteAdditional(track, keys.RecordingId, tags.MbRecordingId);
        WriteAdditional(track, keys.ReleaseTrackId, tags.MbReleaseTrackId);
        WriteAdditional(track, keys.ReleaseId, tags.MbReleaseId);
        WriteAdditional(track, keys.ReleaseGroupId, tags.MbReleaseGroupId);
        WriteAdditional(track, keys.ArtistId, tags.MbArtistId);
        WriteAdditional(track, keys.AlbumArtistId, tags.MbAlbumArtistId);
        WriteAdditional(track, keys.ReleaseType, tags.ReleaseType);
        WriteAdditional(track, keys.ReleaseStatus, tags.ReleaseStatus);
        WriteAdditional(track, keys.AcoustId, tags.AcoustId);

        if (tags.Compilation)
        {
            track.AdditionalFields[keys.Compilation] = keys.CompilationValue;
        }

        WriteAdditional(track, keys.ReplayGainTrackGain, FormatGain(tags.ReplayGainTrackGainDb));
        WriteAdditional(track, keys.ReplayGainTrackPeak, FormatPeak(tags.ReplayGainTrackPeak));

        if (tags.FrontCover is { Length: > 0 } cover)
        {
            track.EmbeddedPictures.Clear();
            track.EmbeddedPictures.Add(PictureInfo.fromBinaryData(
                cover,
                PictureInfo.PIC_TYPE.Front,
                keys.CoverTagType,
                keys.CoverNativeCode,
                1));
        }

        if (!track.Save())
        {
            throw new InvalidOperationException("ATL refused to save the tag.");
        }
    }

    /// <summary>
    /// Every tag system a source file can carry. <c>NATIVE</c> is the format's own system (Vorbis
    /// comments in FLAC/Opus, the <c>ilst</c> atom in M4A), the others exist on MP3.
    /// </summary>
    private static readonly MetaDataIOFactory.TagType[] StrippableTagTypes =
    [
        MetaDataIOFactory.TagType.ID3V1,
        MetaDataIOFactory.TagType.ID3V2,
        MetaDataIOFactory.TagType.APE,
        MetaDataIOFactory.TagType.NATIVE,
    ];

    /// <summary>Whether the container has a tag system of its own (<c>NATIVE</c>); MP3 and raw AAC have only ID3 and APE.</summary>
    private static bool HasNativeTagSystem(string path) =>
        Path.GetExtension(path).TrimStart('.').ToLowerInvariant() is not ("mp3" or "aac");

    private static Dictionary<string, string> ReadFields(string tempPath, FormatKeys keys)
    {
        var track = OpenTrack(tempPath);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        AddString(values, "Title", track.Title);
        AddString(values, "Artist", track.Artist);
        AddString(values, "AlbumArtist", track.AlbumArtist);
        AddString(values, "Album", track.Album);
        AddString(values, "Date", FormatDate(track.Date) ?? FormatYear(track.Year));
        AddString(values, "Isrc", track.ISRC);
        AddString(values, "Genre", track.Genre);
        AddString(values, "Comment", track.Comment);
        AddString(values, "Lyrics", LyricsText(track.Lyrics));
        if (keys.OriginalDate is { } originalDateKey)
        {
            // ATL writes the literal field but maps it on reading to its own (misspelled) key, so it
            // shows up nowhere; the Vorbis comment is read straight from the file instead.
            AddString(values, "OriginalDate",
                GetAdditional(track, originalDateKey)
                    ?? ReadVorbisComment(tempPath, originalDateKey)
                    ?? FormatDate(track.OriginalReleaseDate));
        }
        else if (keys.OriginalDateViaProperty)
        {
            AddString(values, "OriginalDate", FormatDate(track.OriginalReleaseDate));
        }
        AddNumber(values, "TrackNumber", track.TrackNumber > 0 ? track.TrackNumber : null);
        AddNumber(values, "TrackTotal", track.TrackTotal > 0 ? track.TrackTotal : null);
        AddNumber(values, "DiscNumber", track.DiscNumber > 0 ? track.DiscNumber : null);
        AddNumber(values, "DiscTotal", track.DiscTotal > 0 ? track.DiscTotal : null);

        AddString(values, "Artists", GetAdditional(track, keys.Artists));
        AddString(values, "MbRecordingId", GetAdditional(track, keys.RecordingId));
        AddString(values, "MbReleaseTrackId", GetAdditional(track, keys.ReleaseTrackId));
        AddString(values, "MbReleaseId", GetAdditional(track, keys.ReleaseId));
        AddString(values, "MbReleaseGroupId", GetAdditional(track, keys.ReleaseGroupId));
        AddString(values, "MbArtistId", GetAdditional(track, keys.ArtistId));
        AddString(values, "MbAlbumArtistId", GetAdditional(track, keys.AlbumArtistId));
        AddString(values, "ReleaseType", GetAdditional(track, keys.ReleaseType));
        AddString(values, "ReleaseStatus", GetAdditional(track, keys.ReleaseStatus));
        AddString(values, "AcoustId", GetAdditional(track, keys.AcoustId));
        AddString(values, "Compilation", GetAdditional(track, keys.Compilation));
        AddString(values, "ReplayGainTrackGain", GetAdditional(track, keys.ReplayGainTrackGain));
        AddString(values, "ReplayGainTrackPeak", GetAdditional(track, keys.ReplayGainTrackPeak));

        // MP4's covr atom carries no picture type, so ATL reports it as Generic; the embed is verified by
        // the byte count of the single picture the writer left behind rather than by its type.
        if (track.EmbeddedPictures.Count > 0)
        {
            AddNumber(values, "FrontCover", track.EmbeddedPictures[0].PictureData?.Length);
        }

        return values;
    }

    /// <summary>The logical field names mapped to the values they must end up holding.</summary>
    private static Dictionary<string, string> ExpectedFields(TagSet tags, FormatKeys keys)
    {
        var expected = new Dictionary<string, string>(StringComparer.Ordinal);

        AddString(expected, "Title", tags.Title);
        AddString(expected, "Artist", tags.Artist);
        AddString(expected, "AlbumArtist", tags.AlbumArtist);
        AddString(expected, "Album", tags.Album);
        AddString(expected, "Date", tags.Date);
        AddString(expected, "Isrc", tags.Isrc);
        AddString(expected, "Genre", tags.Genre);
        AddString(expected, "Comment", tags.Comment);
        AddString(expected, "Lyrics", NormalizedLyrics(tags.Lyrics));
        if (keys.OriginalDate is not null || keys.OriginalDateViaProperty)
        {
            AddString(expected, "OriginalDate", tags.OriginalDate);
        }
        AddNumber(expected, "TrackNumber", tags.TrackNumber);
        AddNumber(expected, "TrackTotal", tags.TrackTotal);
        AddNumber(expected, "DiscNumber", tags.DiscNumber);
        AddNumber(expected, "DiscTotal", tags.DiscTotal);

        if (tags.Artists.Count > 0)
        {
            expected["Artists"] = string.Join(keys.ArtistsSeparator, tags.Artists);
        }

        AddString(expected, "MbRecordingId", tags.MbRecordingId);
        AddString(expected, "MbReleaseTrackId", tags.MbReleaseTrackId);
        AddString(expected, "MbReleaseId", tags.MbReleaseId);
        AddString(expected, "MbReleaseGroupId", tags.MbReleaseGroupId);
        AddString(expected, "MbArtistId", tags.MbArtistId);
        AddString(expected, "MbAlbumArtistId", tags.MbAlbumArtistId);
        AddString(expected, "ReleaseType", tags.ReleaseType);
        AddString(expected, "ReleaseStatus", tags.ReleaseStatus);
        AddString(expected, "AcoustId", tags.AcoustId);

        if (tags.Compilation)
        {
            expected["Compilation"] = "1";
        }

        AddString(expected, "ReplayGainTrackGain", FormatGain(tags.ReplayGainTrackGainDb));
        AddString(expected, "ReplayGainTrackPeak", FormatPeak(tags.ReplayGainTrackPeak));

        if (tags.FrontCover is { Length: > 0 } cover)
        {
            AddNumber(expected, "FrontCover", cover.Length);
        }

        return expected;
    }

    /// <summary>The ATL <c>AdditionalFields</c> key of every logical field, per format.</summary>
    /// <remarks>
    /// ATL's convention for <c>AdditionalFields</c> is the <em>bare</em> field name in every format: an
    /// ID3v2 free-text field becomes a <c>TXXX</c> frame whose description is the key (writing
    /// <c>TXXX:…</c> would put that literal prefix into the description), and an MP4 free-text field
    /// becomes the <c>----:com.apple.iTunes:…</c> freeform atom whose name is the key. The on-disk
    /// frame/atom each value must end up in is the one in LIBRARY_OUTPUT §7.5, and the read-back tests
    /// assert it frame by frame.
    /// </remarks>
    internal sealed record FormatKeys(
        string Artists,
        string RecordingId,
        string ReleaseTrackId,
        string ReleaseId,
        string ReleaseGroupId,
        string ArtistId,
        string AlbumArtistId,
        string ReleaseType,
        string ReleaseStatus,
        string AcoustId,
        string Compilation,
        string CompilationValue,
        string? OriginalDate,
        bool OriginalDateViaProperty,
        MetaDataIOFactory.TagType CoverTagType,
        string? CoverNativeCode,
        string ReplayGainTrackGain = "REPLAYGAIN_TRACK_GAIN",
        string ReplayGainTrackPeak = "REPLAYGAIN_TRACK_PEAK",
        char ArtistsSeparator = ValueSeparator);

    internal static readonly FormatKeys Id3Keys = new(
        Artists: "ARTISTS",
        RecordingId: "MusicBrainz Track Id",
        ReleaseTrackId: "MusicBrainz Release Track Id",
        ReleaseId: "MusicBrainz Album Id",
        ReleaseGroupId: "MusicBrainz Release Group Id",
        ArtistId: "MusicBrainz Artist Id",
        AlbumArtistId: "MusicBrainz Album Artist Id",
        ReleaseType: "MusicBrainz Album Type",
        ReleaseStatus: "MusicBrainz Album Status",
        AcoustId: "Acoustid Id",
        Compilation: "TCMP",
        CompilationValue: "1",
        OriginalDate: null,
        OriginalDateViaProperty: true,
        CoverTagType: MetaDataIOFactory.TagType.ANY,
        CoverNativeCode: null);

    internal static readonly FormatKeys Mp4Keys = Id3Keys with
    {
        Compilation = "cpil",
        OriginalDateViaProperty = false,
        CoverTagType = MetaDataIOFactory.TagType.ANY,
        CoverNativeCode = "covr",

        // ATL joins an MP4 field's values when it reads them and writes them back as one line of text.
        ArtistsSeparator = ';',
    };

    internal static readonly FormatKeys VorbisKeys = new(
        Artists: "ARTISTS",
        RecordingId: "MUSICBRAINZ_TRACKID",
        ReleaseTrackId: "MUSICBRAINZ_RELEASETRACKID",
        ReleaseId: "MUSICBRAINZ_ALBUMID",
        ReleaseGroupId: "MUSICBRAINZ_RELEASEGROUPID",
        ArtistId: "MUSICBRAINZ_ARTISTID",
        AlbumArtistId: "MUSICBRAINZ_ALBUMARTISTID",
        ReleaseType: "RELEASETYPE",
        ReleaseStatus: "RELEASESTATUS",
        AcoustId: "ACOUSTID_ID",
        Compilation: "COMPILATION",
        CompilationValue: "1",

        // A literal field: ATL's OriginalReleaseDate property writes the Vorbis field as
        // "ORIGINALDATE " (trailing space), which Plex and Picard do not read — seen on the first
        // live import (2026-09-29).
        OriginalDate: "ORIGINALDATE",
        OriginalDateViaProperty: false,
        CoverTagType: MetaDataIOFactory.TagType.ANY,
        CoverNativeCode: null);

    internal static FormatKeys KeysFor(string path) =>
        KeysForExtension(Path.GetExtension(path))
        ?? throw new NotSupportedException("The file's format is not one of MP3, FLAC, Opus or M4A.");

    /// <summary>
    /// Whether the tag writer can write to a file with this extension (with or without the dot). This
    /// is the one list of taggable containers: the decision engine and the import ask it, so a format
    /// the writer would refuse (APE, WavPack, WMA) is turned away before it is ever downloaded or tagged.
    /// </summary>
    /// <param name="extension">The extension, for example <c>flac</c> or <c>.flac</c>.</param>
    /// <returns><see langword="true"/> when the writer supports the container.</returns>
    public static bool CanTag(string? extension) => KeysForExtension(extension) is not null;

    /// <summary>The tag keys of the container an extension names, or <see langword="null"/> when it is not supported.</summary>
    private static FormatKeys? KeysForExtension(string? extension) =>
        (extension ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant() switch
        {
            "mp3" or "aiff" or "aif" or "wav" or "aac" => Id3Keys,
            "m4a" or "m4b" or "mp4" => Mp4Keys,
            "flac" or "opus" or "ogg" or "oga" => VorbisKeys,
            _ => null,
        };

    /// <summary>A track gain as ReplayGain readers expect it: invariant culture, signed, two decimals, <c>-8.52 dB</c>.</summary>
    internal static string? FormatGain(double? gainDb) =>
        gainDb is { } gain && double.IsFinite(gain)
            ? gain.ToString("+0.00;-0.00;+0.00", CultureInfo.InvariantCulture) + " dB"
            : null;

    /// <summary>A true peak as a linear value with six decimals, <c>1.047129</c>.</summary>
    internal static string? FormatPeak(double? peak) =>
        peak is { } value && double.IsFinite(value) && value >= 0
            ? value.ToString("0.000000", CultureInfo.InvariantCulture)
            : null;

    private static void WriteAdditional(Track track, string? key, string? value)
    {
        if (key is not null && Has(value))
        {
            track.AdditionalFields[key] = value;
        }
    }

    /// <summary>Reads one additional field; ATL matches the key ignoring case.</summary>
    internal static string? GetAdditional(Track track, string key) =>
        track.AdditionalFields.TryGetValue(key, out var value) ? value : null;

    /// <summary>
    /// The lyrics as text, normalized: the plain ones, else the synced ones in LRC form (ATL parses LRC text
    /// in a lyrics field into timed phrases and then reports no plain text).
    /// </summary>
    private static string? LyricsText(IEnumerable<LyricsInfo> lyrics)
    {
        var entries = lyrics.ToList();

        return entries.Select(entry => NormalizedLyrics(entry.UnsynchronizedLyrics)).FirstOrDefault(text => text is not null)
            ?? entries
                .Where(entry => entry.SynchronizedLyrics is { Count: > 0 })
                .Select(entry => NormalizedLyrics(entry.FormatSynch()))
                .FirstOrDefault(text => text is not null);
    }

    /// <summary>
    /// Parses a <c>YYYY</c>, <c>YYYY-MM</c> or <c>YYYY-MM-DD</c> date. ATL exposes a date only as a
    /// <see cref="DateTime"/> and carries the written precision itself, so a partial date (year, or
    /// year and month) is padded to its first day here; the read-back comparison is prefix-based to
    /// match. §7.3/§7.5 care that every file of a folder holds the *same* date.
    /// </summary>
    private static bool TryParseDate(string? value, out DateTime date)
    {
        date = default;

        // Exactly the three shapes MusicBrainz dates come in: DateTime.TryParse does not accept a
        // bare year, which is what every pseudo-album carries.
        return Has(value)
            && DateTime.TryParseExact(
                value!.Trim(),
                ["yyyy", "yyyy-MM", "yyyy-MM-dd"],
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out date);
    }

    /// <summary>
    /// The value of a Vorbis comment <paramref name="field"/> (<c>FIELD=value</c>, length-prefixed),
    /// found in the first 16 MB of the file — FLAC and Ogg keep their comments at the start, before
    /// the audio; an embedded cover can push them back by a few MB.
    /// </summary>
    internal static string? ReadVorbisComment(string path, string field)
    {
        var buffer = new byte[16 * 1024 * 1024];
        int read;
        using (var stream = File.OpenRead(path))
        {
            read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        }

        var needle = System.Text.Encoding.ASCII.GetBytes(field + "=");
        var index = buffer.AsSpan(0, read).IndexOf(needle);

        // A Vorbis comment is "<uint32 little-endian length><FIELD=value>".
        if (index < 4)
        {
            return null;
        }

        var length = BitConverter.ToInt32(buffer, index - 4);
        var valueLength = length - needle.Length;

        return valueLength is > 0 and < 256 && index + length <= read
            ? System.Text.Encoding.UTF8.GetString(buffer, index + needle.Length, valueLength)
            : null;
    }

    internal static string? FormatYear(int? year) =>
        year is > 0 ? year.Value.ToString("0000", CultureInfo.InvariantCulture) : null;

    internal static string? FormatDate(DateTime? date) =>
        date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static bool SameValue(string field, string expected, string actual)
    {
        if (field is "Date" or "OriginalDate")
        {
            // ATL carries a date's precision separately; compare on the given string's own precision.
            return actual.StartsWith(expected, StringComparison.Ordinal)
                || expected.StartsWith(actual, StringComparison.Ordinal);
        }

        return string.Equals(expected, actual, StringComparison.Ordinal);
    }

    private static void AddString(Dictionary<string, string> values, string field, string? value)
    {
        if (Has(value))
        {
            values[field] = value;
        }
    }

    private static void AddNumber(Dictionary<string, string> values, string field, int? value)
    {
        if (value is { } number)
        {
            values[field] = number.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static bool Has([NotNullWhen(true)] string? value) => !string.IsNullOrWhiteSpace(value);

    /// <summary>
    /// Lyrics as they are written and expected back: <c>\n</c> line endings and no blank lines around
    /// the text. ATL trims a Vorbis comment when it reads one back, so text that starts or ends with a
    /// newline (LRCLIB serves such records) never read back equal, and the import failed.
    /// </summary>
    private static string? NormalizedLyrics(string? lyrics) =>
        Has(lyrics) ? lyrics.ReplaceLineEndings("\n").Trim() : null;

    private static TagWriteResult Failure(string error) => new(false, error, EmptyWritten);

    private static void DeleteTemp(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                // A copy of a read-only source keeps the attribute; deletion would fail without this.
                File.SetAttributes(tempPath, FileAttributes.Normal);
                File.Delete(tempPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leaving a stray temp file behind is preferable to failing a write that already succeeded.
        }
    }

    [LoggerMessage(EventId = 2101, Level = LogLevel.Debug, Message = "Tagged an audio file with {FieldCount} verified fields.")]
    private partial void LogTagged(int fieldCount);

    [LoggerMessage(EventId = 2102, Level = LogLevel.Debug, Message = "Tagging failed; the original file was left untouched.")]
    private partial void LogFailed(Exception exception);
}

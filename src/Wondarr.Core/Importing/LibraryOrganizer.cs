using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wondarr.Core.Domain;
using Wondarr.Core.Lyrics;
using Wondarr.Core.Media;
using Wondarr.Core.Organizer;
using Wondarr.Core.Persistence;
using Wondarr.Core.Sources;
using Wondarr.Core.Tagging;

namespace Wondarr.Core.Importing;

/// <summary>Which step of <see cref="ILibraryOrganizer.OrganizeAsync"/> stopped the file.</summary>
public enum OrganizeFailure
{
    /// <summary>The file is in the library.</summary>
    None,

    /// <summary>The tag set could not be written; nothing was placed.</summary>
    Tagging,

    /// <summary>The file was tagged but could not be placed.</summary>
    Placement,

    /// <summary>
    /// The library's root folder is missing or carries no marker file (an unmounted share looks like
    /// that), so nothing was written. Not a failure of the file: the caller waits and tries later.
    /// </summary>
    LibraryUnavailable,
}

/// <summary>One file to file under a library: the song it is, where it is, and what it may replace.</summary>
/// <param name="Song">The song the file is, with its credits loaded.</param>
/// <param name="Album">The album context the song is filed under; the tags and the folder follow it.</param>
/// <param name="Credits">Every credited artist, in credit order.</param>
/// <param name="Library">The library the file goes into.</param>
/// <param name="SourcePath">The file as it is now.</param>
/// <param name="Extension">The extension the file is placed with, without the dot.</param>
/// <param name="Media">What the probe measured.</param>
/// <param name="Quality">The quality the file was matched to, for the naming tokens.</param>
/// <param name="SourceType">Where the file came from, one of <see cref="Sources.SourceTypes"/> or <c>reference</c>.</param>
/// <param name="AcoustId">The AcoustID the file was identified by, or <see langword="null"/>.</param>
/// <param name="KeepSource">
/// When set, the source is never modified: a copy of it is staged inside the library root, tagged and
/// placed, and the source stays exactly as it was (adoption from a reference library). When clear,
/// the source itself is tagged and moved (a finished download, which is Wondarr's own file).
/// </param>
/// <param name="ReplacesPath">The file this one replaces, recycled by the placer; <see langword="null"/> for none.</param>
/// <param name="LookUpLyrics">
/// Whether to ask LRCLIB for the track's lyrics. Clear means the file is already the library's own
/// (Compact, refile, a move to another library, a conversion): the lookup is skipped, no sidecar is
/// written, and the tag writer carries over the lyrics embedded in it, and its cover when none could be
/// fetched. They are read from the replaced file when there is one, because a conversion's
/// output carries neither.
/// </param>
/// <param name="ReplayGainDb">
/// The file's measured ReplayGain track gain, or <see langword="null"/>. It is written only when the
/// target library has ReplayGain on, so a move into a library without it drops the tags.
/// </param>
/// <param name="ReplayGainPeak">The file's measured true peak (linear), written together with the gain.</param>
/// <param name="BeforeTransfer">Told the final path just before the file moves there; see <see cref="PlacementRequest"/>.</param>
public sealed record OrganizeRequest(
    Song Song,
    AlbumContext Album,
    IReadOnlyList<(Artist Artist, ArtistRole Role)> Credits,
    Library Library,
    string SourcePath,
    string Extension,
    MediaInfo Media,
    Quality Quality,
    string SourceType,
    string? AcoustId,
    bool KeepSource,
    string? ReplacesPath,
    bool LookUpLyrics = true,
    double? ReplayGainDb = null,
    double? ReplayGainPeak = null,
    Func<string?, Task>? BeforeTransfer = null);

/// <summary>How organising one file ended.</summary>
/// <param name="Failure">The step that stopped the file, or <see cref="OrganizeFailure.None"/>.</param>
/// <param name="Error">The failing step's own message (the tag writer's or the placer's), or <see langword="null"/>.</param>
/// <param name="FinalPath">Where the file is now in the library, or where the placer left it.</param>
/// <param name="RecycledPath">Where the replaced file went, or <see langword="null"/>.</param>
/// <param name="TagsWritten">The fields the tag writer verified, for the file row's snapshot.</param>
/// <param name="CoverJpgPath">
/// The album folder's <c>cover.jpg</c>, when this call wrote it; <see langword="null"/> when the
/// layout has no album folder, the library does not want one, there was no JPEG cover, or one was
/// already there.
/// </param>
/// <param name="LyricsPath">
/// The lyrics sidecar written beside the placed file, when this call wrote one; <see langword="null"/>
/// when LRCLIB had nothing, the library does not want sidecars, or the file already had one of either
/// kind.
/// </param>
public sealed record OrganizeResult(
    OrganizeFailure Failure,
    string? Error,
    string? FinalPath,
    string? RecycledPath,
    IReadOnlyDictionary<string, string> TagsWritten,
    string? CoverJpgPath = null,
    string? LyricsPath = null)
{
    /// <summary>Gets a value indicating whether the file is in the library.</summary>
    public bool Success => Failure == OrganizeFailure.None && FinalPath is not null;
}

/// <summary>
/// Files one audio file under a library: the full tag set with the cover, the path from the library's
/// naming template, and the placement over whatever it replaces (ARCHITECTURE §5.2 steps 9–10). The
/// import pipeline, adoption and the Compact library task all file songs through it, so every file
/// in a library is tagged and named by the same rules.
/// </summary>
public interface ILibraryOrganizer
{
    /// <summary>Tags, names and places one file.</summary>
    /// <param name="request">The file, the song it is and the library it goes into.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>Where the file ended up, or which step stopped it.</returns>
    Task<OrganizeResult> OrganizeAsync(OrganizeRequest request, CancellationToken cancellationToken);
}

/// <summary>The one implementation of <see cref="ILibraryOrganizer"/>.</summary>
public sealed partial class LibraryOrganizer : ILibraryOrganizer
{
    /// <summary>
    /// The hidden folder under a library root where a kept source's copy is tagged before it is placed.
    /// Inside the root, so the final move is a rename on the same file system; hidden, so neither the
    /// reference scan nor Plex's scanner picks up a half-finished file.
    /// </summary>
    internal const string StagingFolderName = ".wondarr-staging";

    /// <summary>The name of the album folder's art sidecar.</summary>
    internal const string CoverJpgName = "cover.jpg";

    private static readonly IReadOnlyDictionary<string, string> NothingWritten = new Dictionary<string, string>();

    /// <summary>The lookup used when there is nothing to ask LRCLIB about, or nothing wanted.</summary>
    private static readonly LyricsLookup NoLyrics = new(LyricsLookupStatus.NotFound, null, null, null);

    /// <summary>How a sidecar is encoded: UTF-8, and without a byte-order mark.</summary>
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ITagWriter _tagWriter;
    private readonly IFilePlacer _placer;
    private readonly ICoverFetcher _coverFetcher;
    private readonly IDiskOperations _disk;
    private readonly ILibraryRoots _roots;
    private readonly WondarrDbContext _db;
    private readonly ICoverImageProcessor _coverProcessor;
    private readonly ILrclibClient _lrclib;
    private readonly IOptionsMonitor<LyricsOptions> _lyricsOptions;
    private readonly IOptionsMonitor<ImportOptions> _options;
    private readonly ILogger<LibraryOrganizer> _logger;

    /// <summary>Initialises a new instance of the <see cref="LibraryOrganizer"/> class.</summary>
    /// <param name="tagWriter">Writes the tag set into the file.</param>
    /// <param name="placer">Puts the file at its library path, recycling what it replaces.</param>
    /// <param name="coverFetcher">Downloads the cover to embed.</param>
    /// <param name="disk">Stages the copy of a kept source and writes the folder's cover.</param>
    /// <param name="roots">Refuses to write into a library whose root is not marked.</param>
    /// <param name="db">Reads the album contexts of the folder the file is landing in.</param>
    /// <param name="coverProcessor">Bounds the cover before it is embedded.</param>
    /// <param name="lrclib">Asks LRCLIB for the track's lyrics; a failure there is never an import failure.</param>
    /// <param name="lyricsOptions">Whether lyrics are looked up at all.</param>
    /// <param name="options">The permissions applied to the cover Wondarr writes.</param>
    /// <param name="logger">The logger.</param>
    public LibraryOrganizer(
        ITagWriter tagWriter,
        IFilePlacer placer,
        ICoverFetcher coverFetcher,
        IDiskOperations disk,
        ILibraryRoots roots,
        WondarrDbContext db,
        ICoverImageProcessor coverProcessor,
        ILrclibClient lrclib,
        IOptionsMonitor<LyricsOptions> lyricsOptions,
        IOptionsMonitor<ImportOptions> options,
        ILogger<LibraryOrganizer> logger)
    {
        ArgumentNullException.ThrowIfNull(tagWriter);
        ArgumentNullException.ThrowIfNull(placer);
        ArgumentNullException.ThrowIfNull(coverFetcher);
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(coverProcessor);
        ArgumentNullException.ThrowIfNull(lrclib);
        ArgumentNullException.ThrowIfNull(lyricsOptions);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _tagWriter = tagWriter;
        _placer = placer;
        _coverFetcher = coverFetcher;
        _disk = disk;
        _roots = roots;
        _db = db;
        _coverProcessor = coverProcessor;
        _lrclib = lrclib;
        _lyricsOptions = lyricsOptions;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<OrganizeResult> OrganizeAsync(OrganizeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Before anything is written, staging copy included: a root that is missing or unmarked is
        // probably an unmounted share, and creating the folders under it would fill the host's own disk.
        var rootStatus = _roots.Check(request.Library.RootPath);

        if (rootStatus != LibraryRootStatus.Ready)
        {
            return new OrganizeResult(
                OrganizeFailure.LibraryUnavailable,
                _roots.Describe(request.Library, rootStatus),
                null,
                null,
                NothingWritten);
        }

        var sidecar = LibrarySidecarOptions.Parse(request.Library.SidecarOptions);

        await AlignWithFolderAsync(_db, _logger, request.Song.Id, request.Library.Id, request.Album, cancellationToken)
            .ConfigureAwait(false);

        var workingPath = request.SourcePath;
        string? staged = null;

        if (request.KeepSource)
        {
            // The tag writer replaces the file it is given, so a source that must stay untouched is
            // never handed to it: a copy is, and it is that copy which moves into the library. A hard
            // link would not do — writing the tags through it would rewrite the source as well.
            staged = Path.Combine(
                request.Library.RootPath,
                StagingFolderName,
                string.Concat(Guid.NewGuid().ToString("N"), ".", request.Extension));
            _disk.CreateDirectory(Path.GetDirectoryName(staged)!);
            _disk.CopyFile(request.SourcePath, staged);
            workingPath = staged;
        }

        try
        {
            // Lyrics are a nicety, so they are asked for once, here, and every outcome other than a hit
            // simply means the file carries no lyrics: the lookup cannot fail or delay the organize
            // beyond the client's own bounded timeout.
            var lyrics = await LookupLyricsAsync(request, cancellationToken).ConfigureAwait(false);

            // --- Tag ----------------------------------------------------------------------------
            var cover = await _coverFetcher
                .FetchAsync(request.Album.CoverUrl, cancellationToken)
                .ConfigureAwait(false);

            if (cover is not null)
            {
                // Bounded before it is embedded: the same bytes are what every file of the album
                // carries and what the folder's cover.jpg holds.
                cover = await _coverProcessor
                    .PrepareAsync(cover, sidecar.CoverMaxEdge, cancellationToken)
                    .ConfigureAwait(false);
            }

            var tags = TagSetBuilder.Build(
                request.Song,
                request.Album,
                request.Credits,
                request.AcoustId,
                cover,
                request.Library.ReplayGain ? request.ReplayGainDb : null,
                request.Library.ReplayGain ? request.ReplayGainPeak : null);

            if (lyrics.Status == LyricsLookupStatus.Found && !string.IsNullOrWhiteSpace(lyrics.PlainLyrics))
            {
                // The tag carries the unsynced text; the sidecar written below is what carries timing.
                tags = tags with { Lyrics = lyrics.PlainLyrics };
            }

            if (!request.LookUpLyrics)
            {
                // The writer strips every tag first, so what the library's own file embeds is lost unless
                // the writer is told where to read it.
                tags = tags with { KeepEmbeddedFrom = request.ReplacesPath ?? workingPath };
            }

            var tagResult = await _tagWriter.WriteAsync(workingPath, tags, cancellationToken).ConfigureAwait(false);

            if (!tagResult.Success)
            {
                return new OrganizeResult(OrganizeFailure.Tagging, tagResult.Error, null, null, NothingWritten);
            }

            // --- Name ---------------------------------------------------------------------------
            var relative = RelativePathFor(
                request.Song,
                request.Album,
                PrimaryArtist(request.Song, request.Credits),
                request.Media,
                request.Quality,
                request.SourceType,
                request.Library,
                request.Extension);

            // --- Place --------------------------------------------------------------------------
            var placement = await _placer
                .PlaceAsync(
                    new PlacementRequest(
                        workingPath,
                        request.Library.RootPath,
                        relative,
                        request.Extension,
                        TransferMode.Move,
                        request.ReplacesPath,
                        request.Library.Name,
                        request.BeforeTransfer),
                    cancellationToken)
                .ConfigureAwait(false);

            if (placement.RootUnavailable)
            {
                // The share dropped between the organizer's check and the placement: a wait.
                return new OrganizeResult(
                    OrganizeFailure.LibraryUnavailable,
                    placement.Error,
                    null,
                    placement.RecycledPath,
                    NothingWritten);
            }

            if (!placement.Success || placement.FinalPath is null)
            {
                return new OrganizeResult(
                    OrganizeFailure.Placement,
                    placement.Error,
                    placement.FinalPath,
                    placement.RecycledPath,
                    tagResult.Written);
            }

            if (string.Equals(placement.FinalPath, staged, StringComparison.Ordinal))
            {
                staged = null;
            }

            // The file is in the library now, so the folder can take its art. A failure here is a
            // missing sidecar, never a failed import: the audio file stays exactly where it is.
            var coverJpg = WriteCoverJpg(request, placement.FinalPath, cover, sidecar);

            // Likewise a missing sidecar, and never a failed import: sidecars are per file, so every
            // layout gets them, album folder or not.
            var lyricsSidecar = WriteLyricsSidecar(placement.FinalPath, lyrics, sidecar);

            return new OrganizeResult(
                OrganizeFailure.None,
                null,
                placement.FinalPath,
                placement.RecycledPath,
                tagResult.Written,
                coverJpg,
                lyricsSidecar);
        }
        finally
        {
            if (staged is not null)
            {
                DeleteStaged(staged);
            }
        }
    }

    /// <summary>
    /// Where the file goes inside the library root, as the library's naming template renders it: the
    /// pure naming step of <see cref="OrganizeAsync"/>, so the Compact planner can say where a song
    /// would land without placing anything.
    /// </summary>
    /// <param name="song">The song the file satisfies.</param>
    /// <param name="album">The album context the song is filed under.</param>
    /// <param name="primaryArtist">The song's primary artist.</param>
    /// <param name="media">What the probe measured; the planner rebuilds it from the file row.</param>
    /// <param name="quality">The quality the file was matched to.</param>
    /// <param name="sourceType">Where the file came from, one of <see cref="Sources.SourceTypes"/>.</param>
    /// <param name="library">The library whose template and layout decide the path.</param>
    /// <param name="extension">The file's extension without the dot, lower-case.</param>
    /// <returns>The path relative to the library root, with no extension.</returns>
    internal static string RelativePathFor(
        Song song,
        AlbumContext album,
        Artist primaryArtist,
        MediaInfo media,
        Quality quality,
        string? sourceType,
        Library library,
        string extension)
    {
        var template = NamingTemplate.Effective(library.Layout, library.NamingTemplate);

        return NamingTemplate.Render(
            template,
            NamingValuesBuilder.Build(
                song,
                album,
                primaryArtist,
                media,
                quality,
                sourceType ?? string.Empty),
            new NamingOptions(Extension: extension));
    }

    /// <summary>The song's primary artist: the one it points at, or the first credit there is.</summary>
    internal static Artist PrimaryArtist(Song song, IReadOnlyList<(Artist Artist, ArtistRole Role)> credits)
    {
        foreach (var credit in credits)
        {
            if (credit.Artist.Id == song.PrimaryArtistId)
            {
                return credit.Artist;
            }
        }

        foreach (var credit in credits)
        {
            if (credit.Role == ArtistRole.Main)
            {
                return credit.Artist;
            }
        }

        return credits.Count > 0
            ? credits[0].Artist
            : throw new InvalidOperationException(
                string.Concat(
                    "Song ",
                    song.Id.ToString(CultureInfo.InvariantCulture),
                    " has no credited artist."));
    }

    /// <summary>
    /// Brings the file's album context in line with the folder it is landing in, so the folder's tags
    /// keep saying one thing (LIBRARY_OUTPUT.md §7.3–7.4). The reference is the lowest-id file of the
    /// same album key in the same library — a real file that is already there. The caller's own save
    /// persists the correction: <paramref name="album"/> is the entity it tracks. The
    /// correction is made before anything can fail, so a caller whose organize failed must not save
    /// that entity (import clears its change tracker on failure; adoption and compaction must too).
    /// </summary>
    internal static async Task AlignWithFolderAsync(
        WondarrDbContext database,
        ILogger logger,
        long songId,
        long libraryId,
        AlbumContext album,
        CancellationToken cancellationToken)
    {
        var folder = database.AlbumContexts
            .AsNoTracking()
            .Where(context => context.AlbumKey == album.AlbumKey
                && context.SongId != songId
                && context.Song.LibraryId == libraryId
                && context.Song.File != null

                // A reference-owned song's file sits in the user's own folder, not in this album
                // folder, so it says nothing about what this folder's tags are.
                && context.Song.File.SourceType != SourceTypes.Reference);

        var reference = await folder
            .OrderBy(context => context.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (reference is not null)
        {
            var changed = AlbumFolderConsistency.Align(album, reference);

            if (changed.Count > 0)
            {
                LogFolderAligned(logger, songId, string.Join(", ", changed));
            }
        }

        // Reported, never repaired: the file keeps its number, and the user decides which of the two
        // is the mistake. A file without a number collides with nothing (EF translates null == null
        // as IS NULL, so the comparison needs a real number on both sides).
        if (album.TrackNo is not { } track)
        {
            return;
        }

        var disc = album.DiscNo ?? 1;
        var taken = await folder
            .AnyAsync(
                context => (context.DiscNo ?? 1) == disc && context.TrackNo != null && context.TrackNo == track,
                cancellationToken)
            .ConfigureAwait(false);

        if (taken)
        {
            LogTrackNumberTaken(logger, songId, disc, track);
        }
    }

    /// <summary>
    /// Writes the album folder's <c>cover.jpg</c> if this call is the first to put a file in it. An
    /// existing cover is never replaced: the first file placed into a folder decides its art.
    /// </summary>
    /// <param name="request">The file's request, which carries the library's layout.</param>
    /// <param name="finalPath">Where the file was placed; the cover goes beside it.</param>
    /// <param name="cover">The processed cover, or <see langword="null"/> when there was none.</param>
    /// <param name="sidecar">The library's sidecar options.</param>
    /// <returns>The path written, or <see langword="null"/> when nothing was written.</returns>
    private string? WriteCoverJpg(
        OrganizeRequest request,
        string finalPath,
        byte[]? cover,
        LibrarySidecarOptions sidecar)
    {
        if (cover is null
            || !sidecar.CoverJpg
            || !LibrarySidecarOptions.HasAlbumFolder(request.Library.Layout)
            || !IsJpeg(cover))
        {
            return null;
        }

        var folder = Path.GetDirectoryName(finalPath);

        if (string.IsNullOrEmpty(folder))
        {
            return null;
        }

        var target = Path.Combine(folder, CoverJpgName);

        if (_disk.FileExists(target))
        {
            return null;
        }

        // A name of its own per attempt, so two files of one album landing at once never share a
        // half-written cover, and only this call's own file is ever removed.
        var partial = string.Concat(target, ".", Guid.NewGuid().ToString("N"), DiskOperations.PartialSuffix);

        try
        {
            _disk.WriteAllBytes(partial, cover);

            try
            {
                _disk.MoveFile(partial, target);
            }
            catch (IOException) when (_disk.FileExists(target))
            {
                // Another file of the same folder wrote the cover between the check and the move.
                DeletePartial(partial);

                return null;
            }
            catch
            {
                DeletePartial(partial);

                throw;
            }

            ApplyFilePermissions(target);

            return target;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A write that failed part-way (a full disk) leaves its partial behind; the move's own
            // failures already removed theirs, and deleting a missing file is a no-op.
            DeletePartial(partial);
            LogCoverJpgNotWritten(_logger, target, exception.Message);

            return null;
        }
    }

    /// <summary>
    /// Asks LRCLIB for the track's lyrics, when the library wants them and the file's length is known.
    /// The length is what makes a lookup a match rather than a guess, so a file with no measured
    /// duration is not looked up at all.
    /// </summary>
    /// <param name="request">The file, the song it is and the library it goes into.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>The lookup, or a miss when there was nothing to ask about.</returns>
    private async Task<LyricsLookup> LookupLyricsAsync(
        OrganizeRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.LookUpLyrics
            || !_lyricsOptions.CurrentValue.Enabled
            || request.Media.DurationMs <= 0
            || string.IsNullOrWhiteSpace(request.Song.Title)
            || request.Credits.Count == 0)
        {
            return NoLyrics;
        }

        var artist = PrimaryArtist(request.Song, request.Credits).Name;

        if (string.IsNullOrWhiteSpace(artist))
        {
            return NoLyrics;
        }

        return await _lrclib
            .FindAsync(
                request.Song.Title,
                artist,
                (int)Math.Round(request.Media.DurationMs / 1000.0),
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the lyrics sidecar beside the placed file, exactly as <see cref="WriteCoverJpg"/> writes
    /// the folder's cover: through a half-written partial, never over a file that is already there, and
    /// never at the cost of the import. A sidecar belongs to one track, so every layout gets one.
    /// </summary>
    /// <param name="finalPath">Where the file was placed; the sidecar goes beside it.</param>
    /// <param name="lyrics">What LRCLIB answered.</param>
    /// <param name="sidecar">The library's sidecar options.</param>
    /// <returns>The path written, or <see langword="null"/> when nothing was written.</returns>
    private string? WriteLyricsSidecar(
        string finalPath,
        LyricsLookup lyrics,
        LibrarySidecarOptions sidecar)
    {
        if (lyrics.Status != LyricsLookupStatus.Found || !sidecar.Lyrics)
        {
            return null;
        }

        var target = LyricsSidecar.PathFor(finalPath, lyrics);

        if (target is null)
        {
            return null;
        }

        // A user's own lyrics file wins, whichever extension ours would have used.
        if (_disk.FileExists(Path.ChangeExtension(finalPath, LyricsSidecar.SyncedExtension))
            || _disk.FileExists(Path.ChangeExtension(finalPath, LyricsSidecar.PlainExtension)))
        {
            return null;
        }

        // A name of its own per attempt, so two files landing at once never share a half-written
        // sidecar, and only this call's own file is ever removed.
        var partial = string.Concat(target, ".", Guid.NewGuid().ToString("N"), DiskOperations.PartialSuffix);

        try
        {
            // UTF-8 without a BOM: a byte-order mark would show up as the first character of the lyrics.
            _disk.WriteAllBytes(partial, Utf8NoBom.GetBytes(LyricsSidecar.ContentFor(lyrics)));

            try
            {
                _disk.MoveFile(partial, target);
            }
            catch (IOException) when (_disk.FileExists(target))
            {
                // Another file of the same track wrote a sidecar between the check and the move.
                DeletePartial(partial);

                return null;
            }
            catch
            {
                DeletePartial(partial);

                throw;
            }

            ApplyFilePermissions(target);

            return target;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DeletePartial(partial);
            LogLyricsNotWritten(_logger, target, exception.Message);

            return null;
        }
    }

    /// <summary>Gives a sidecar the configured file mode, as the placer does for the audio file.</summary>
    private void ApplyFilePermissions(string target)
    {
        var options = _options.CurrentValue;

        if (options.SetPermissions)
        {
            _disk.SetUnixFileMode(target, ImportOptions.ParseMode(options.FileMode));
        }
    }

    /// <summary>Drops a half-written cover. Its own failure is not worth reporting.</summary>
    private void DeletePartial(string partial)
    {
        try
        {
            if (_disk.FileExists(partial))
            {
                _disk.DeleteFile(partial);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogPartialNotDeleted(_logger, partial, exception.Message);
        }
    }

    private static bool IsJpeg(byte[] image) =>
        image.Length >= 3 && image[0] == 0xFF && image[1] == 0xD8 && image[2] == 0xFF;

    /// <summary>
    /// Removes a staged copy that did not make it into the library. After a successful placement the
    /// copy has moved, so there is nothing left to remove.
    /// </summary>
    private void DeleteStaged(string staged)
    {
        try
        {
            if (_disk.FileExists(staged))
            {
                _disk.DeleteFile(staged);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogStagedNotDeleted(_logger, staged, exception.Message);
        }
    }

    [LoggerMessage(EventId = 2301, Level = LogLevel.Warning, Message = "Could not remove the staged copy {Path}: {Reason}")]
    private static partial void LogStagedNotDeleted(ILogger logger, string path, string reason);

    [LoggerMessage(
        EventId = 2302,
        Level = LogLevel.Warning,
        Message = "Song {SongId} was filed against a folder that disagrees with it; took the folder's: {Fields}")]
    private static partial void LogFolderAligned(ILogger logger, long songId, string fields);

    [LoggerMessage(
        EventId = 2303,
        Level = LogLevel.Warning,
        Message = "Song {SongId} holds (disc {Disc}, track {Track}), which another file of the same folder already holds.")]
    private static partial void LogTrackNumberTaken(ILogger logger, long songId, int disc, int track);

    [LoggerMessage(EventId = 2304, Level = LogLevel.Warning, Message = "Could not write {Path}: {Reason}")]
    private static partial void LogCoverJpgNotWritten(ILogger logger, string path, string reason);

    [LoggerMessage(EventId = 2305, Level = LogLevel.Warning, Message = "Could not remove the half-written cover {Path}: {Reason}")]
    private static partial void LogPartialNotDeleted(ILogger logger, string path, string reason);

    [LoggerMessage(EventId = 2306, Level = LogLevel.Warning, Message = "Could not write the lyrics sidecar {Path}: {Reason}")]
    private static partial void LogLyricsNotWritten(ILogger logger, string path, string reason);
}

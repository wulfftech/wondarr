using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Wondarr.Core.Domain;
using Wondarr.Core.HealthCheck;
using Wondarr.Core.Identity;
using Wondarr.Core.Jobs;
using Wondarr.Core.Media;
using Wondarr.Core.Metadata.AcoustId;
using Wondarr.Core.Metadata.CoverArt;
using Wondarr.Core.Metadata.MusicBrainz;
using Wondarr.Core.Organizer;
using Wondarr.Core.Persistence;
using Wondarr.Core.References;
using Wondarr.Core.Searching;
using Wondarr.Core.Songs;
using Wondarr.Core.Sources;
using Wondarr.Core.Tagging;
using Wondarr.Core.Tests.Persistence;
using Xunit;

namespace Wondarr.Core.Tests.References;

/// <summary>
/// Deleting a song leaves its reference row Identified with no song, and adding the recording again links
/// the file back to it (finding R34). The files are real, so the scanner can walk them.
/// </summary>
public sealed class ReferenceRelinkTests : IDisposable
{
    private static readonly JsonSerializerOptions StoredJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _root = Directory.CreateTempSubdirectory("wondarr-relink-").FullName;
    private readonly SqliteTestDatabase _database = new();
    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2026, 9, 30, 12, 0, 0, TimeSpan.Zero));
    private readonly IIdentityResolver _resolver = Substitute.For<IIdentityResolver>();
    private readonly IFingerprinter _fingerprinter = Substitute.For<IFingerprinter>();
    private readonly IAcoustIdClient _acoustId = Substitute.For<IAcoustIdClient>();
    private readonly IMusicBrainzClient _musicBrainz = Substitute.For<IMusicBrainzClient>();
    private readonly ICoverArtResolver _coverArt = Substitute.For<ICoverArtResolver>();
    private readonly ICommandQueue _commands = Substitute.For<ICommandQueue>();
    private readonly IMediaProbe _probe = Substitute.For<IMediaProbe>();

    public ReferenceRelinkTests()
    {
        _coverArt.ResolveAsync(Arg.Any<CoverArtRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CoverArt("https://cover.example/album.jpg", "coverartarchive"));
        _probe.ProbeReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new MediaProbeResult(
                true,
                new MediaInfo("flac", "flac", 900, 44100, 16, 2, 248_000, true, 1024),
                null)));
    }

    /// <summary>Deletes this test's temp database and files.</summary>
    public void Dispose()
    {
        _database.Dispose();
        Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deleting_a_song_keeps_its_row_identified_and_remembers_the_recording(bool massEditor)
    {
        await using var context = await ContextAsync();
        var (library, row, songId) = await OwnedSongAsync(context, "a.flac");

        await DeleteAsync(context, songId, massEditor);

        var stored = await context.ReferenceFiles.AsNoTracking().SingleAsync();
        stored.State.Should().Be(ReferenceFileState.Identified);
        stored.SongId.Should().BeNull();
        stored.DeletedSongMbRecordingId.Should().Be("m-a");
        (await context.SongFiles.CountAsync()).Should().Be(0);
        File.Exists(Path.Combine(library.RootPath, row.RelativePath)).Should().BeTrue();
    }

    [Fact]
    public async Task An_identified_row_with_no_song_is_scanned_counted_and_checked_without_errors()
    {
        await using var context = await ContextAsync();
        var (library, _, songId) = await OwnedSongAsync(context, "a.flac");
        await DeleteAsync(context, songId, massEditor: false);
        context.ChangeTracker.Clear();

        var scan = await Scanner(context).ScanAsync(library.Id, null, CancellationToken.None);
        var identify = await Identifier(context, NewSongService(context))
            .IdentifyPendingAsync(library.Id, null, CancellationToken.None);

        scan.Unchanged.Should().Be(1);
        scan.Released.Should().Be(0);
        identify.Should().Be(new ReferenceIdentifyResult(0, 0, 0, 0));
        (await context.ReferenceFiles.AsNoTracking().SingleAsync()).State.Should().Be(ReferenceFileState.Identified);
        (await context.Songs.CountAsync()).Should().Be(0, "a scan does not bring a deleted song back");

        var health = await new ReferenceMissingFilesHealthCheck(context).CheckAsync(CancellationToken.None);
        health.Type.Should().Be(HealthCheckResult.Ok);
        (await ReferenceLibraryService.Replaced(context).CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Adding_the_song_again_links_the_file_back_and_searches_for_nothing()
    {
        await using var context = await ContextAsync();
        var (_, row, songId) = await OwnedSongAsync(context, "a.flac");
        await DeleteAsync(context, songId, massEditor: false);
        _commands.ClearReceivedCalls();

        var added = await NewSongService(context)
            .AddIdentitiesAsync([Identity("m-a", "Get Lucky")], new SongAddOptions(), CancellationToken.None);

        context.Database.CurrentTransaction.Should().BeNull();
        var stored = await context.ReferenceFiles.AsNoTracking().SingleAsync();
        stored.State.Should().Be(ReferenceFileState.Identified);
        stored.SongId.Should().Be(added[0].Song.Id);
        stored.DeletedSongMbRecordingId.Should().BeNull();

        var file = await context.SongFiles.AsNoTracking().SingleAsync();
        file.SongId.Should().Be(added[0].Song.Id);
        file.SourceType.Should().Be(SourceTypes.Reference);
        file.Path.Should().EndWith(row.RelativePath);
        _commands.ReceivedCalls().Should().BeEmpty("the user's own file holds the song");
    }

    [Fact]
    public async Task Two_files_of_a_deleted_song_come_back_as_one_file_and_a_duplicate()
    {
        await using var context = await ContextAsync();
        var (library, _, songId) = await OwnedSongAsync(context, "a.flac");
        var second = NewRow(library.Id, "b.flac");
        second.SongId = songId;
        second.State = ReferenceFileState.Identified;
        context.ReferenceFiles.Add(second);
        await context.SaveChangesAsync();
        await DeleteAsync(context, songId, massEditor: true);

        var added = await NewSongService(context)
            .AddIdentitiesAsync([Identity("m-a", "Get Lucky")], new SongAddOptions(), CancellationToken.None);

        var rows = await context.ReferenceFiles.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
        rows.Should().OnlyContain(r => r.SongId == added[0].Song.Id && r.State == ReferenceFileState.Identified);
        rows[0].Message.Should().BeNull();
        rows[1].Message.Should().StartWith("duplicate");
        (await context.SongFiles.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_row_missing_when_its_song_is_added_again_is_linked_when_the_file_returns()
    {
        await using var context = await ContextAsync();
        var (library, row, songId) = await OwnedSongAsync(context, "a.flac");
        await DeleteAsync(context, songId, massEditor: false);

        // A second file keeps the walk from reading as an unmounted share.
        Write("other.flac");
        var path = Path.Combine(_root, row.RelativePath);
        var away = path + ".away";
        File.Move(path, away);
        context.ChangeTracker.Clear();
        await Scanner(context).ScanAsync(library.Id, null, CancellationToken.None);

        var added = await NewSongService(context)
            .AddIdentitiesAsync([Identity("m-a", "Get Lucky")], new SongAddOptions { SearchOnAdd = false }, CancellationToken.None);
        (await context.SongFiles.CountAsync()).Should().Be(0);

        File.Move(away, path);
        context.ChangeTracker.Clear();
        await Scanner(context).ScanAsync(library.Id, null, CancellationToken.None);

        var stored = await context.ReferenceFiles.AsNoTracking().SingleAsync(r => r.Id == row.Id);
        stored.State.Should().Be(ReferenceFileState.Identified);
        stored.SongId.Should().Be(added[0].Song.Id);
        (await context.SongFiles.AsNoTracking().SingleAsync()).SongId.Should().Be(added[0].Song.Id);
    }

    [Fact]
    public async Task Skipping_an_orphaned_row_forgets_the_deleted_song()
    {
        await using var context = await ContextAsync();
        var (_, row, songId) = await OwnedSongAsync(context, "a.flac");
        await DeleteAsync(context, songId, massEditor: false);

        await MatchService(context).ResolveAsync(
            row.Id,
            new ReferenceResolveChoice(null, null, null, true),
            CancellationToken.None);
        await NewSongService(context)
            .AddIdentitiesAsync([Identity("m-a", "Get Lucky")], new SongAddOptions { SearchOnAdd = false }, CancellationToken.None);

        var stored = await context.ReferenceFiles.AsNoTracking().SingleAsync();
        stored.State.Should().Be(ReferenceFileState.Skipped);
        stored.SongId.Should().BeNull();
        (await context.SongFiles.CountAsync()).Should().Be(0);
    }

    // --- Set-up ---------------------------------------------------------------------------------

    private void Write(string relativePath)
    {
        var path = Path.Combine(_root, relativePath);
        File.WriteAllText(path, "audio");
        File.SetLastWriteTimeUtc(path, _timeProvider.GetUtcNow().UtcDateTime);
    }

    private ReferenceFile NewRow(long libraryId, string relativePath)
    {
        Write(relativePath);
        var info = new FileInfo(Path.Combine(_root, relativePath));

        return new ReferenceFile
        {
            ReferenceLibraryId = libraryId,
            RelativePath = relativePath,
            Size = info.Length,
            ModifiedAt = info.LastWriteTimeUtc,
            LastSeenAt = info.LastWriteTimeUtc,
            Probe = ProbeJson(),
            Tags = TagsJson("m-a"),
            State = ReferenceFileState.Pending,
        };
    }

    /// <summary>A song added and linked the way a reference scan does it.</summary>
    private async Task<(ReferenceLibrary Library, ReferenceFile Row, long SongId)> OwnedSongAsync(
        WondarrDbContext context,
        string relativePath)
    {
        var library = new ReferenceLibrary { Name = "Music", RootPath = _root };
        context.ReferenceLibraries.Add(library);
        await context.SaveChangesAsync();

        var row = NewRow(library.Id, relativePath);
        context.ReferenceFiles.Add(row);
        await context.SaveChangesAsync();
        _resolver.GetIdentityAsync("m-a", null, Arg.Any<CancellationToken>()).Returns(Identity("m-a", "Get Lucky"));

        await Identifier(context, NewSongService(context)).IdentifyPendingAsync(library.Id, null, CancellationToken.None);
        context.ChangeTracker.Clear();

        var songId = (await context.Songs.AsNoTracking().SingleAsync()).Id;

        return (library, row, songId);
    }

    private async Task DeleteAsync(WondarrDbContext context, long songId, bool massEditor)
    {
        if (massEditor)
        {
            var editor = new SongEditorService(context, NewSongService(context), _commands);
            (await editor.DeleteAsync([songId], CancellationToken.None)).Should().Be(1);
        }
        else
        {
            (await NewSongService(context).DeleteAsync(songId, CancellationToken.None)).Should().BeTrue();
        }
    }

    private ReferenceScanner Scanner(WondarrDbContext database) =>
        new(database, _probe, Substitute.For<ITagReader>(), _timeProvider, NullLogger<ReferenceScanner>.Instance);

    private static string ProbeJson() =>
        JsonSerializer.Serialize(new MediaInfo("flac", "flac", 900, 44100, 16, 2, 248_000, true, 25_000_000), StoredJson);

    private static string TagsJson(string mbid) =>
        JsonSerializer.Serialize(
            new FileTags(null, null, null, null, null, null, mbid, null, null, null, null, null, null, null, null),
            StoredJson);

    private static SongIdentity Identity(string mbRecordingId, string title) => new()
    {
        Source = "musicbrainz",
        MbRecordingId = mbRecordingId,
        Title = title,
        ArtistCredit = "Daft Punk",
        Artists = [new IdentityArtist("Daft Punk", "Daft Punk", "a1", null, ArtistRole.Main, 0)],
        DurationMs = 248_000,
        ReleaseOptions =
        [
            new ReleaseOption
            {
                Key = "r-" + mbRecordingId,
                MbReleaseId = "r-" + mbRecordingId,
                Title = "Random Access Memories",
                AlbumArtist = "Daft Punk",
            },
        ],
    };

    private async Task<WondarrDbContext> ContextAsync()
    {
        await _database.MigrateAsync(_timeProvider);

        return _database.CreateContext(_timeProvider);
    }

    /// <summary>A song service with <c>search.search_on_add</c> <b>on</b>, which is the setting that caused the defect.</summary>
    private SongService NewSongService(WondarrDbContext context)
    {
        var counter = 0;
        var options = Substitute.For<IOptionsMonitor<SearchOptions>>();

        options.CurrentValue.Returns(new SearchOptions { SearchOnAdd = true });

        return new SongService(
            context,
            _resolver,
            new AlbumPolicyEngine(() => new Guid(++counter, 0, 0, new byte[8])),
            _musicBrainz,
            _coverArt,
            _commands,
            options,
            NullLogger<SongService>.Instance);
    }

    private ReferenceIdentifier Identifier(WondarrDbContext context, ISongService songs) =>
        new(
            context,
            _resolver,
            songs,
            _fingerprinter,
            _acoustId,
            new FixedOptions<ReferenceOptions>(new ReferenceOptions()),
            _timeProvider,
            NullLogger<ReferenceIdentifier>.Instance);

    private ReferenceMatchService MatchService(WondarrDbContext context) =>
        new(context, _resolver, _musicBrainz, NewSongService(context), _commands, _timeProvider, NullLogger<ReferenceMatchService>.Instance);

    private sealed class FixedOptions<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = value;

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}

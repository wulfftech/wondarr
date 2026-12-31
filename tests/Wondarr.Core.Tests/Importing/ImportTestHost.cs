using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Wondarr.Core.Blocklisting;
using Wondarr.Core.Decisions;
using Wondarr.Core.Domain;
using Wondarr.Core.History;
using Wondarr.Core.Importing;
using Wondarr.Core.Lyrics;
using Wondarr.Core.Media;
using Wondarr.Core.Metadata.AcoustId;
using Wondarr.Core.Messaging;
using Wondarr.Core.MusicVideos;
using Wondarr.Core.Organizer;
using Wondarr.Core.Profiles;
using Wondarr.Core.Persistence;
using Wondarr.Core.Searching;
using Wondarr.Core.Sources;
using Wondarr.Core.Tagging;
using Wondarr.Core.Tests.Persistence;
using Wondarr.Core.Tests.Searching;
using Wondarr.Core.Tests.Support;
using Wondarr.Core.Verification;

namespace Wondarr.Core.Tests.Importing;

/// <summary>
/// One test's worth of importing: a real SQLite database, a fake clock, a real download file in a temp
/// folder, and the real blocklist, reputation and history services next to fakes for everything that
/// touches the network, the tags or the library.
/// </summary>
internal sealed class ImportTestHost : IAsyncDisposable
{
    /// <summary>The album context the happy path is filed under, as the default library renders it.</summary>
    public const string DaftPunkRelativePath = "Daft Punk/Random Access Memories (2013)/08 - Get Lucky";

    private readonly SqliteTestDatabase _database;
    private readonly ServiceProvider _services;
    private readonly IServiceScope _scope;
    private readonly string _downloads;

    private ImportTestHost(
        SqliteTestDatabase database,
        ServiceProvider services,
        IServiceScope scope,
        FakeTimeProvider time,
        string downloads)
    {
        _database = database;
        _services = services;
        _scope = scope;
        _downloads = downloads;
        Time = time;
    }

    /// <summary>
    /// The library root, inside the test's own temp folder. The default library is seeded at
    /// <c>/data/music</c>, and the organizer writes real sidecars (<c>cover.jpg</c>, lyrics) beside
    /// the "placed" path, so the host moves the root before a test can touch the machine's real disk.
    /// Forward slashes, like the paths the fake placer builds.
    /// </summary>
    public string LibraryRoot { get; private init; } = string.Empty;

    /// <summary>The temp database the host runs on.</summary>
    public SqliteTestDatabase Database => _database;

    /// <summary>The fake clock every service reads; it starts at 2026-09-29T12:00Z.</summary>
    public FakeTimeProvider Time { get; }

    /// <summary>The search limits the import reads.</summary>
    public SearchOptions Options { get; private init; } = new();

    /// <summary>The import pipeline under test.</summary>
    public IImportService Import => _scope.ServiceProvider.GetRequiredService<IImportService>();

    /// <summary>A fresh import over a new scope, as the queue poll would get one.</summary>
    public IImportService FreshImport()
    {
        var scope = _services.CreateScope();

        return scope.ServiceProvider.GetRequiredService<IImportService>();
    }

    /// <summary>A queue tracker over the host's own services, as the process that starts next would have.</summary>
    public QueueTracker NextProcess() =>
        new(
            _services.GetRequiredService<IServiceScopeFactory>(),
            _services.GetServices<ISourceProvider>(),
            new TestOptionsMonitor<QueueOptions>(new QueueOptions()),
            _services.GetRequiredService<IOptionsMonitor<SearchOptions>>(),
            Time,
            _services.GetRequiredService<ILogger<QueueTracker>>());

    /// <summary>The scoped database context the services share.</summary>
    public WondarrDbContext Context => _scope.ServiceProvider.GetRequiredService<WondarrDbContext>();

    /// <summary>The real peer reputation and ignore list.</summary>
    public ISoulseekUserService Users => _scope.ServiceProvider.GetRequiredService<ISoulseekUserService>();

    /// <summary>The real blocklist.</summary>
    public IBlocklistService Blocklist => _scope.ServiceProvider.GetRequiredService<IBlocklistService>();

    /// <summary>The real song lifecycle log.</summary>
    public IHistoryService History => _scope.ServiceProvider.GetRequiredService<IHistoryService>();

    /// <summary>The scripted verifier.</summary>
    public FakeDownloadVerifier Verifier { get; private init; } = null!;

    /// <summary>The scripted transcoder, which hands files straight back unless a test says otherwise.</summary>
    public FakeTranscoder Transcoder { get; private init; } = null!;

    /// <summary>The scripted probe, which answers with a decodable FLAC unless a test says otherwise.</summary>
    public FakeMediaProbe Probe { get; private init; } = null!;

    /// <summary>The scripted spectral analyzer, which finds a genuine file unless a test says otherwise.</summary>
    public FakeSpectralAnalyzer Spectral { get; private init; } = null!;

    /// <summary>The import options the host runs on, so a test can switch the fake-lossless check.</summary>
    public ImportOptions ImportOptions { get; private init; } = null!;

    /// <summary>The <c>music_videos</c> settings the import reads, which start at the defaults (the folder layout).</summary>
    public MusicVideoOptions MusicVideoOptions { get; private init; } = null!;

    /// <summary>The scripted loudness analyzer, which finds a fixed gain unless a test says otherwise.</summary>
    public FakeReplayGainAnalyzer ReplayGain { get; private init; } = null!;

    /// <summary>The scripted tag writer.</summary>
    public FakeTagWriter TagWriter { get; private init; } = null!;

    /// <summary>The scripted placer.</summary>
    public FakeFilePlacer Placer { get; private init; } = null!;

    /// <summary>The scripted cover fetcher.</summary>
    public FakeCoverFetcher Covers { get; private init; } = null!;

    /// <summary>The scripted lyrics client, which finds nothing unless a test says otherwise.</summary>
    public FakeLrclibClient Lrclib { get; private init; } = null!;

    /// <summary>The cover processor that hands every image straight back.</summary>
    public FakeCoverImageProcessor CoverProcessor { get; private init; } = null!;

    /// <summary>What the process knows about the AcoustID key, shared by every import.</summary>
    public AcoustIdKeyState KeyState => _services.GetRequiredService<AcoustIdKeyState>();

    /// <summary>The scripted search service, which records the next-attempt asks; not used by a host made with a source.</summary>
    public FakeSongSearchService Search { get; private init; } = null!;

    /// <summary>The search the services use: the real one on a host made with a source.</summary>
    public ISongSearchService SearchInUse => _scope.ServiceProvider.GetRequiredService<ISongSearchService>();

    /// <summary>Every log line written so far, formatted as it would reach the log file.</summary>
    public List<string> LogMessages { get; private init; } = null!;

    /// <summary>The event aggregator, which records what was published.</summary>
    public RecordingEventAggregator Events { get; private init; } = null!;

    /// <summary>The per-song file lock the import and a compaction share in the race tests.</summary>
    public ISongFileLock SongFileLock => _scope.ServiceProvider.GetRequiredService<ISongFileLock>();

    /// <summary>Builds a host over a fresh database and a fresh downloads folder.</summary>
    /// <param name="configure">Changes the search limits before the services read them.</param>
    /// <param name="source">A source for the real search and the queue poll to use, instead of the scripted search.</param>
    public static async Task<ImportTestHost> CreateAsync(Action<SearchOptions>? configure = null, ISourceProvider? source = null)
    {
        var database = new SqliteTestDatabase();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero));
        await database.MigrateAsync(time);

        var options = new SearchOptions();
        configure?.Invoke(options);

        var downloads = Path.Combine(Path.GetTempPath(), "wondarr-import-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(downloads);

        var libraryRoot = Path.Combine(downloads, "library").Replace('\\', '/');
        TestLibraryRoots.Mark(libraryRoot);

        await using (var seedContext = database.CreateContext(time))
        {
            var seeded = await seedContext.Libraries.SingleAsync(entry => entry.Id == SeedData.DefaultLibraryId);
            seeded.RootPath = libraryRoot;
            await seedContext.SaveChangesAsync();
        }

        var verifier = new FakeDownloadVerifier();
        var transcoder = new FakeTranscoder();
        var probe = new FakeMediaProbe();
        var spectral = new FakeSpectralAnalyzer();
        var importOptions = new ImportOptions
        {
            // Nothing the import options name may be a default path on the machine running the test.
            RecycleBinPath = Path.Combine(downloads, "recycle"),
            ContainerStagingPath = Path.Combine(downloads, "containers"),
        };
        var tagWriter = new FakeTagWriter();
        var replayGain = new FakeReplayGainAnalyzer();
        var placer = new FakeFilePlacer();
        var covers = new FakeCoverFetcher();
        var coverProcessor = new FakeCoverImageProcessor();
        var lrclib = new FakeLrclibClient();
        var search = new FakeSongSearchService();
        var events = new RecordingEventAggregator();
        var songFileLock = new SongFileLock();

        var services = new ServiceCollection();
        var logMessages = new List<string>();

        services.AddLogging(logging => logging.AddProvider(new CapturingLoggerProvider(logMessages)));
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<IOptionsMonitor<SearchOptions>>(new TestOptionsMonitor<SearchOptions>(options));
        services.AddSingleton<IOptionsMonitor<ImportOptions>>(new TestOptionsMonitor<ImportOptions>(importOptions));
        services.AddSingleton<IOptionsMonitor<LyricsOptions>>(new TestOptionsMonitor<LyricsOptions>(new LyricsOptions()));

        var musicVideoOptions = new MusicVideoOptions { Layout = MusicVideoOptions.BesideTrackLayout };
        services.AddSingleton<IOptionsMonitor<MusicVideoOptions>>(new TestOptionsMonitor<MusicVideoOptions>(musicVideoOptions));
        services.AddSingleton<ILrclibClient>(lrclib);
        services.AddSingleton<ICoverImageProcessor>(coverProcessor);
        services.AddSingleton<IDownloadVerifier>(verifier);
        services.AddSingleton<ITranscoder>(transcoder);
        services.AddSingleton<IMediaProbe>(probe);
        services.AddSingleton<ISpectralAnalyzer>(spectral);
        services.AddSingleton<ITagWriter>(tagWriter);
        services.AddSingleton<IReplayGainAnalyzer>(replayGain);
        services.AddSingleton<IFilePlacer>(placer);
        services.AddSingleton<ICoverFetcher>(covers);

        if (source is null)
        {
            services.AddSingleton<ISongSearchService>(search);
        }
        else
        {
            services.AddSingleton(source);
            services.AddSingleton<DecisionEngine>();
            services.AddSingleton<SlotWaiters>();
            services.AddScoped<SlotWaitContext>();
            services.AddScoped<ISearchRunService, SearchRunService>();
            services.AddScoped<ISongSearchService, SongSearchService>();
        }

        services.AddSingleton<IEventAggregator>(events);
        services.AddSingleton<ISongFileLock>(songFileLock);
        services.AddSingleton<AcoustIdKeyState>();
        services.AddSingleton<ImportTimeouts>();
        services.AddDbContext<WondarrDbContext>(builder => builder
            .UseSqlite($"Data Source={database.FilePath}")
            .UseSnakeCaseNamingConvention());
        services.AddScoped<IBlocklistService, BlocklistService>();
        services.AddScoped<ISoulseekUserService, SoulseekUserService>();
        services.AddScoped<IHistoryService, HistoryService>();
        services.AddSingleton<IDiskOperations, DiskOperations>();
        services.AddSingleton<ILibraryRoots, LibraryRoots>();
        services.AddScoped<ILibraryOrganizer, LibraryOrganizer>();
        services.AddScoped<IImportService, ImportService>();
        services.AddScoped<IQueueService, QueueService>();

        var built = services.BuildServiceProvider();
        var scope = built.CreateScope();

        return new ImportTestHost(database, built, scope, time, downloads)
        {
            LibraryRoot = libraryRoot,
            Options = options,
            Verifier = verifier,
            Transcoder = transcoder,
            Probe = probe,
            Spectral = spectral,
            ImportOptions = importOptions,
            MusicVideoOptions = musicVideoOptions,
            TagWriter = tagWriter,
            ReplayGain = replayGain,
            Placer = placer,
            Covers = covers,
            Lrclib = lrclib,
            CoverProcessor = coverProcessor,
            Search = search,
            Events = events,
            LogMessages = logMessages,
        };
    }

    /// <summary>Collects every log line the services under test wrote, as the formatted message.</summary>
    private sealed class CapturingLoggerProvider(List<string> messages) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(List<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (messages)
                {
                    messages.Add(formatter(state, exception));
                }
            }
        }
    }

    /// <summary>Inserts one complete grab, and the download it produced.</summary>
    public async Task<ImportSeed> SeedAsync(Action<ImportSeedOptions>? configure = null)
    {
        var options = new ImportSeedOptions();
        configure?.Invoke(options);

        await using var context = _database.CreateContext(Time);

        var artist = new Artist
        {
            Name = options.ArtistName,
            SortName = options.ArtistName,
            MbArtistId = options.MbArtistId,
        };

        context.Artists.Add(artist);
        await context.SaveChangesAsync();

        var song = new Song
        {
            Title = options.Title,
            ArtistCredit = options.ArtistCredit ?? options.ArtistName,
            PrimaryArtistId = artist.Id,
            MbRecordingId = options.MbRecordingId,
            DurationMs = options.DurationMs,
            VersionFlags = [.. options.VersionFlags],
            Monitored = true,
            QualityProfileId = options.QualityProfileId,
            LibraryId = SeedData.DefaultLibraryId,
            AddedBy = "api",
        };

        context.Songs.Add(song);
        await context.SaveChangesAsync();

        context.SongArtists.Add(new SongArtist
        {
            SongId = song.Id,
            ArtistId = artist.Id,
            Role = ArtistRole.Main,
            Position = 1,
        });

        var albumKey = options.AlbumKey ?? string.Concat("album-", song.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));

        context.AlbumContexts.Add(new AlbumContext
        {
            SongId = song.Id,
            Kind = options.Kind,
            AlbumTitle = options.AlbumTitle,
            AlbumArtist = options.AlbumArtist,
            AlbumKey = albumKey,
            MbReleaseId = options.MbReleaseId,
            MbReleaseGroupId = options.MbReleaseGroupId,
            TrackNo = options.TrackNo,
            DiscNo = options.DiscNo,
            TotalTracks = options.TotalTracks,
            Date = options.Date,
            OriginalDate = options.OriginalDate,
            CoverUrl = options.CoverUrl,
            IsVariousArtists = options.VariousArtists,
        });

        long? songFileId = null;

        if (options.CurrentFilePath is { } currentPath)
        {
            var file = new SongFile
            {
                SongId = song.Id,
                Path = currentPath,
                Size = 10_000_000,
                Codec = "mp3",
                Container = "mp3",
                QualityId = options.CurrentFileQualityId,
                SourceType = options.CurrentFileSourceType,
                ImportedAt = Time.GetUtcNow().UtcDateTime.AddDays(-1),
            };

            context.SongFiles.Add(file);
            await context.SaveChangesAsync();

            songFileId = file.Id;
        }

        var run = new SearchRun
        {
            SongId = song.Id,
            Trigger = options.UserPicked ? SearchTrigger.Manual : SearchTrigger.Automatic,
            StartedAt = Time.GetUtcNow().UtcDateTime,
        };

        context.SearchRuns.Add(run);
        await context.SaveChangesAsync();

        var remotePath = options.RemotePath ?? string.Concat("Music\\Daft Punk\\", options.DownloadName);

        var candidate = new CandidateRecord
        {
            SearchRunId = run.Id,
            SongId = song.Id,
            SourceType = options.SourceType,
            BlocklistKey = BlocklistKeys.Soulseek(options.Provider, remotePath),
            DisplayName = options.DownloadName,
            RemotePath = remotePath,
            Provider = options.Provider,
            QualityId = 36,
            SizeBytes = 30_000_000,
            DurationMs = 369_000,
            Score = 900,
            Accepted = true,
            Grabbed = true,
        };

        context.Candidates.Add(candidate);
        await context.SaveChangesAsync();

        // Exactly the folder the item's Destination names: the source downloads into <downloads>/wondarr/<guid>.
        var directory = Path.Combine(_downloads, "wondarr", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        var downloadPath = Path.Combine(directory, options.DownloadName);

        if (options.CreateDownload)
        {
            await File.WriteAllBytesAsync(downloadPath, new byte[64]);
        }

        var item = new QueueItem
        {
            SongId = song.Id,
            CandidateId = candidate.Id,
            SearchRunId = run.Id,
            SourceType = options.SourceType,
            Destination = "wondarr/" + Path.GetFileName(directory),
            State = options.State,
            Progress = 0.5,
            Attempt = options.Attempt,
            UserPicked = options.UserPicked,
            SizeBytes = 30_000_000,
            DownloadPath = options.WithDownloadPath ? downloadPath : null,
        };

        context.QueueItems.Add(item);
        await context.SaveChangesAsync();

        return new ImportSeed(
            song.Id,
            item.Id,
            run.Id,
            candidate.Id,
            remotePath,
            candidate.BlocklistKey,
            directory,
            downloadPath,
            songFileId);
    }

    /// <summary>Points one queue item at a download path of the test's choosing.</summary>
    public async Task SetDownloadPathAsync(long queueItemId, string? downloadPath)
    {
        await using var context = _database.CreateContext(Time);

        var item = await context.QueueItems.SingleAsync(entry => entry.Id == queueItemId);
        item.DownloadPath = downloadPath;

        await context.SaveChangesAsync();
    }

    /// <summary>Sets the default library's output policy, or clears it back to the default.</summary>
    public async Task SetLibraryOutputPolicyAsync(string? outputPolicy)
    {
        await using var context = _database.CreateContext(Time);

        var library = await context.Libraries.SingleAsync(entry => entry.Id == SeedData.DefaultLibraryId);
        library.OutputPolicy = outputPolicy;

        await context.SaveChangesAsync();
    }

    /// <summary>Switches ReplayGain on or off for the default library.</summary>
    public async Task SetLibraryReplayGainAsync(bool on)
    {
        await using var context = _database.CreateContext(Time);

        var library = await context.Libraries.SingleAsync(entry => entry.Id == SeedData.DefaultLibraryId);
        library.ReplayGain = on;

        await context.SaveChangesAsync();
    }

    /// <summary>
    /// Inserts a <c>song_file</c> row for a song through its own context — behind the back of the
    /// import under test: a library file, whose row the import's save then collides with, or a reference
    /// file, as identification links one to a song that had none.
    /// </summary>
    /// <returns>The new row's id.</returns>
    public async Task<long> InsertSongFileBehindAsync(long songId, string path, string sourceType = SourceTypes.Soulseek)
    {
        await using var context = _database.CreateContext(Time);

        var file = new SongFile
        {
            SongId = songId,
            Path = path,
            Codec = "flac",
            Container = "flac",
            QualityId = 36,
            SourceType = sourceType,
            ImportedAt = Time.GetUtcNow().UtcDateTime,
        };

        context.SongFiles.Add(file);
        await context.SaveChangesAsync();

        return file.Id;
    }

    /// <summary>
    /// Points a song's <c>song_file</c> row at another file through its own context — behind the back of
    /// the import under test, as a reference scan points a song at a second copy of its file.
    /// </summary>
    public async Task RepointSongFileBehindAsync(long songId, string path, long qualityId)
    {
        await using var context = _database.CreateContext(Time);

        await context.SongFiles
            .Where(file => file.SongId == songId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(file => file.Path, path)
                .SetProperty(file => file.QualityId, qualityId));
    }

    /// <summary>
    /// Deletes a song's <c>song_file</c> row through its own context — behind the back of the import
    /// under test, as a reference scan lets go of a reference file that has gone missing.
    /// </summary>
    public async Task DeleteSongFileBehindAsync(long songId)
    {
        await using var context = _database.CreateContext(Time);

        await context.SongFiles.Where(file => file.SongId == songId).ExecuteDeleteAsync();
    }

    /// <summary>Inserts a second song that already holds the given recording id.</summary>
    public async Task<long> SeedOtherSongAsync(string mbRecordingId)
    {
        await using var context = _database.CreateContext(Time);

        var artist = new Artist { Name = "Aphex Twin", SortName = "Aphex Twin" };
        context.Artists.Add(artist);
        await context.SaveChangesAsync();

        var song = new Song
        {
            Title = "Xtal",
            ArtistCredit = artist.Name,
            PrimaryArtistId = artist.Id,
            MbRecordingId = mbRecordingId,
            QualityProfileId = SeedData.StandardProfileId,
            LibraryId = SeedData.DefaultLibraryId,
            AddedBy = "api",
        };

        context.Songs.Add(song);
        await context.SaveChangesAsync();

        return song.Id;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _scope.Dispose();
        await _services.DisposeAsync();
        _database.Dispose();

        if (Directory.Exists(_downloads))
        {
            Directory.Delete(_downloads, recursive: true);
        }
    }
}

/// <summary>What one <see cref="ImportTestHost.SeedAsync"/> produced.</summary>
/// <param name="SongId">The song's id.</param>
/// <param name="QueueItemId">The queue item's id, which is what the import is handed.</param>
/// <param name="SearchRunId">The run the grab belongs to.</param>
/// <param name="CandidateId">The grabbed candidate's id.</param>
/// <param name="RemotePath">The candidate's remote path.</param>
/// <param name="BlocklistKey">The candidate's blocklist key.</param>
/// <param name="DownloadDirectory">The folder the source downloaded into.</param>
/// <param name="DownloadPath">The downloaded file.</param>
/// <param name="SongFileId">The file the song already held, when it had one.</param>
internal sealed record ImportSeed(
    long SongId,
    long QueueItemId,
    long SearchRunId,
    long CandidateId,
    string RemotePath,
    string BlocklistKey,
    string DownloadDirectory,
    string DownloadPath,
    long? SongFileId);

/// <summary>The knobs one seeded grab can be given.</summary>
internal sealed class ImportSeedOptions
{
    /// <summary>The track title.</summary>
    public string Title { get; set; } = "Get Lucky";

    /// <summary>The artist name.</summary>
    public string ArtistName { get; set; } = "Daft Punk";

    /// <summary>The artist's MusicBrainz id.</summary>
    public string? MbArtistId { get; set; } = "056e4f3e-d505-4dad-8ec1-d04f521cbb56";

    /// <summary>The display credit, when it differs from the artist name.</summary>
    public string? ArtistCredit { get; set; }

    /// <summary>The album title.</summary>
    public string AlbumTitle { get; set; } = "Random Access Memories";

    /// <summary>The album artist.</summary>
    public string AlbumArtist { get; set; } = "Daft Punk";

    /// <summary>The folder grouping key; a synthetic UUID unless a test says otherwise.</summary>
    public string? AlbumKey { get; set; }

    /// <summary>The real release MBID, when the context has one.</summary>
    public string? MbReleaseId { get; set; }

    /// <summary>The release-group MBID.</summary>
    public string? MbReleaseGroupId { get; set; } = "4b3d5e6a-1c2b-4a5f-8e9d-0a1b2c3d4e5f";

    /// <summary>The album context's shape.</summary>
    public AlbumContextKind Kind { get; set; } = AlbumContextKind.Album;

    /// <summary>Whether the album artist is "Various Artists".</summary>
    public bool VariousArtists { get; set; }

    /// <summary>The album context date.</summary>
    public string? Date { get; set; } = "2013-05-17";

    /// <summary>The recording's first release date.</summary>
    public string? OriginalDate { get; set; }

    /// <summary>The track number.</summary>
    public int? TrackNo { get; set; } = 8;

    /// <summary>The disc number.</summary>
    public int? DiscNo { get; set; }

    /// <summary>The track total.</summary>
    public int? TotalTracks { get; set; } = 13;

    /// <summary>The recording's MusicBrainz id, when it has one.</summary>
    public string? MbRecordingId { get; set; }

    /// <summary>The song's known duration.</summary>
    public int? DurationMs { get; set; } = 369_000;

    /// <summary>The song's version flags, as wire names.</summary>
    public List<string> VersionFlags { get; } = [];

    /// <summary>The quality profile the song is judged against.</summary>
    public long QualityProfileId { get; set; } = SeedData.StandardProfileId;

    /// <summary>The cover URL the album context carries.</summary>
    public string? CoverUrl { get; set; }

    /// <summary>The file the song already holds, when it holds one.</summary>
    public string? CurrentFilePath { get; set; }

    /// <summary>The quality of the file the song already holds.</summary>
    public long CurrentFileQualityId { get; set; } = 29;

    /// <summary>Where the file the song already holds came from — a reference-library scan, or a grab.</summary>
    public string CurrentFileSourceType { get; set; } = SourceTypes.Soulseek;

    /// <summary>The queue item's state.</summary>
    public QueueItemState State { get; set; } = QueueItemState.Completed;

    /// <summary>The downloaded file's name, extension included.</summary>
    public string DownloadName { get; set; } = "08 - Get Lucky.flac";

    /// <summary>Which automatic attempt this grab is.</summary>
    public int Attempt { get; set; } = 1;

    /// <summary>Whether the user picked the candidate in the interactive search.</summary>
    public bool UserPicked { get; set; }

    /// <summary>The source the grab went through.</summary>
    public string SourceType { get; set; } = SourceTypes.Soulseek;

    /// <summary>The peer that served the file.</summary>
    public string Provider { get; set; } = "peer";

    /// <summary>
    /// The candidate's remote path, when the test names one: a YouTube candidate's remote path is
    /// the video id, which the import builds the transcode target's name from.
    /// </summary>
    public string? RemotePath { get; set; }

    /// <summary>Whether the downloaded file exists on disk.</summary>
    public bool CreateDownload { get; set; } = true;

    /// <summary>Whether the item carries a download path at all.</summary>
    public bool WithDownloadPath { get; set; } = true;
}

/// <summary>A verifier that returns one scripted verdict and records what it was asked.</summary>
internal sealed class FakeDownloadVerifier : IDownloadVerifier
{
    /// <summary>The verdict every call returns.</summary>
    public VerificationResult Result { get; set; } = Passed();

    /// <summary>Run inside every verification before the verdict is returned, to block the import.</summary>
    public Func<VerificationRequest, Task>? OnVerifyAsync { get; set; }

    /// <summary>Every request the verifier was handed.</summary>
    public List<VerificationRequest> Requests { get; } = [];

    /// <summary>A FLAC the probe would have measured.</summary>
    public static MediaInfo Flac(long sizeBytes = 30_000_000) =>
        new("flac", "flac", 1000, 44_100, 16, 2, 369_000, true, sizeBytes);

    /// <summary>A passing verdict at the given measured quality.</summary>
    public static VerificationResult Passed(long qualityId = 36, MediaInfo? media = null) =>
        new(
            VerificationOutcome.Passed,
            "Fingerprint matches the song's MusicBrainz recording (score 0.95)",
            media ?? Flac(),
            qualityId,
            "acoustid-1",
            0.95,
            null,
            null,
            true);

    /// <inheritdoc />
    public async Task<VerificationResult> VerifyAsync(VerificationRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);

        if (OnVerifyAsync is { } hook)
        {
            await hook(request);
        }

        // The contract the real verifier holds: a file the import transcoded on the way in is
        // reported at the quality of the source it came from, not the one the probe measures.
        var result = request.SourceQualityId is { } source && Result.MeasuredQualityId is not null
            ? Result with { MeasuredQualityId = source }
            : Result;

        return result;
    }
}

/// <summary>
/// A transcoder that records what it was asked and answers with the scripted result: by default it
/// "writes" the destination by copying the source, so the import's file handling runs for real.
/// </summary>
internal sealed class FakeTranscoder : ITranscoder
{
    /// <summary>What the next call returns, or <see langword="null"/> to copy the source to the destination.</summary>
    public TranscodeResult? Result { get; set; }

    /// <summary>Thrown by every call when set.</summary>
    public Exception? Failure { get; set; }

    /// <summary>Every transcode the import asked for.</summary>
    public List<(string SourcePath, OutputPolicy Policy, string DestinationPath, bool SourceIsLossless)> Requests { get; } = [];

    /// <inheritdoc />
    public Task<TranscodeResult> TranscodeAsync(
        string sourcePath,
        OutputPolicy policy,
        string destinationPath,
        bool sourceIsLossless,
        CancellationToken cancellationToken)
    {
        Requests.Add((sourcePath, policy, destinationPath, sourceIsLossless));

        if (Failure is { } failure)
        {
            return Task.FromException<TranscodeResult>(failure);
        }

        if (Result is { } scripted)
        {
            return Task.FromResult(scripted);
        }

        // The default: behave like a real transcode, so the import's delete-and-continue runs.
        File.Copy(sourcePath, destinationPath);

        return Task.FromResult(new TranscodeResult(destinationPath, policy.Container));
    }
}

/// <summary>A probe that records what it was asked and answers with one scripted result.</summary>
internal sealed class FakeMediaProbe : IMediaProbe
{
    /// <summary>The answer every call returns; a decodable FLAC unless a test says otherwise.</summary>
    public MediaProbeResult Result { get; set; } = new(true, Flac(), null);

    /// <summary>Every file the probe was asked about.</summary>
    public List<string> Requests { get; } = [];

    /// <summary>Runs on each probe, so a test can change the database between a read and a record.</summary>
    public Func<string, Task>? OnProbe { get; set; }

    /// <summary>A lossless FLAC, 44.1 kHz 16-bit, as ffprobe would have measured it.</summary>
    public static MediaInfo Flac() => new("flac", "flac", 1000, 44_100, 16, 2, 369_000, true, 30_000_000);

    /// <inheritdoc />
    public async Task<MediaProbeResult> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        Requests.Add(path);

        if (OnProbe is not null)
        {
            await OnProbe(path);
        }

        return Result;
    }
}

/// <summary>A spectral analyzer that records what it was asked and answers with one scripted verdict.</summary>
internal sealed class FakeSpectralAnalyzer : ISpectralAnalyzer
{
    /// <summary>The answer every call returns; genuine unless a test says otherwise.</summary>
    public SpectralVerdict Verdict { get; set; } = new(SpectralOutcome.Genuine, null, 100);

    /// <summary>Every file the analyzer was asked about, with the duration it was given.</summary>
    public List<(string Path, int DurationMs)> Requests { get; } = [];

    /// <inheritdoc />
    public Task<SpectralVerdict> AnalyzeAsync(string path, int durationMs, CancellationToken cancellationToken)
    {
        Requests.Add((path, durationMs));

        return Task.FromResult(Verdict);
    }
}

/// <summary>A tag writer that records the tag sets it was handed.</summary>
internal sealed class FakeTagWriter : ITagWriter
{
    private static readonly IReadOnlyDictionary<string, string> Empty =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Whether the write succeeds.</summary>
    public bool Success { get; set; } = true;

    /// <summary>Why it failed, when it does.</summary>
    public string? Error { get; set; } = "The file is not readable audio.";

    /// <summary>The fields a successful write reports.</summary>
    public IReadOnlyDictionary<string, string> Written { get; set; } =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["Title"] = "Get Lucky" };

    /// <summary>Every write the writer was asked for.</summary>
    public List<CapturedTagWrite> Writes { get; } = [];

    /// <summary>Run after each write is recorded, to move the world under the organizer's feet.</summary>
    public Action? AfterWrite { get; set; }

    /// <inheritdoc />
    public Task<TagWriteResult> WriteAsync(string path, TagSet tags, CancellationToken cancellationToken = default)
    {
        Writes.Add(new CapturedTagWrite(path, tags));
        AfterWrite?.Invoke();

        return Task.FromResult(Success
            ? new TagWriteResult(true, null, Written)
            : new TagWriteResult(false, Error, Empty));
    }

    /// <summary>Every in-place ReplayGain write the writer was asked for.</summary>
    public List<(string Path, double GainDb, double Peak)> ReplayGainWrites { get; } = [];

    /// <inheritdoc />
    public Task<TagWriteResult> WriteReplayGainAsync(
        string path,
        double gainDb,
        double peak,
        CancellationToken cancellationToken = default)
    {
        ReplayGainWrites.Add((path, gainDb, peak));

        return Task.FromResult(Success
            ? new TagWriteResult(
                true,
                null,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ReplayGainTrackGain"] = TagWriter.FormatGain(gainDb)!,
                    ["ReplayGainTrackPeak"] = TagWriter.FormatPeak(peak)!,
                })
            : new TagWriteResult(false, Error, Empty));
    }
}

/// <summary>A loudness analyzer that records what it was asked to measure.</summary>
internal sealed class FakeReplayGainAnalyzer : IReplayGainAnalyzer
{
    /// <summary>What a measurement returns; <see langword="null"/> is a failed measurement.</summary>
    public ReplayGainValues? Values { get; set; } = new(-8.52, 1.047129);

    /// <summary>Run for each measurement, to fail one file and not another.</summary>
    public Func<string, ReplayGainValues?>? Answer { get; set; }

    /// <summary>Every path measured, in order.</summary>
    public List<string> Measured { get; } = [];

    /// <inheritdoc />
    public Task<ReplayGainValues?> MeasureAsync(string path, CancellationToken cancellationToken)
    {
        Measured.Add(path);

        return Task.FromResult(Answer is null ? Values : Answer(path));
    }
}

/// <summary>One tag write a <see cref="FakeTagWriter"/> was asked for.</summary>
/// <param name="Path">The file it was asked to tag.</param>
/// <param name="Tags">The tags it was asked to write.</param>
internal sealed record CapturedTagWrite(string Path, TagSet Tags);

/// <summary>A placer that computes where the file would go and records the request.</summary>
internal sealed class FakeFilePlacer : IFilePlacer
{
    /// <summary>Whether the placement succeeds.</summary>
    public bool Success { get; set; } = true;

    /// <summary>Why it failed, when it does.</summary>
    public string? Error { get; set; } = "The library root is not writable.";

    /// <summary>
    /// When set, the placement puts the file at its target and still reports this error, as a failed
    /// chmod or a download that could not be removed does.
    /// </summary>
    public string? LandedWithError { get; set; }

    /// <summary>
    /// When set, the placement fails after the replaced file went to the bin and could not be put
    /// back: the result carries this recycled path and no final path.
    /// </summary>
    public string? StrandedRecycledPath { get; set; }

    /// <summary>Run just before a placement is reported, to move the world under the import's feet.</summary>
    public Func<PlacementRequest, Task>? OnPlaceAsync { get; set; }

    /// <summary>Every placement the placer was asked for.</summary>
    public List<PlacementRequest> Requests { get; } = [];

    /// <summary>Where the file would land, derived from the request the caller made.</summary>
    public static string TargetOf(PlacementRequest request) =>
        request.LibraryRoot.TrimEnd('/')
        + "/"
        + request.RelativePathWithoutExtension
        + "."
        + request.Extension;

    /// <inheritdoc />
    public async Task<PlacementResult> PlaceAsync(PlacementRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);

        if (request.BeforeTransfer is { } beforeTransfer)
        {
            await beforeTransfer(TargetOf(request));
        }

        if (OnPlaceAsync is { } hook)
        {
            await hook(request);
        }

        if (LandedWithError is { } landedError)
        {
            var landedTarget = TargetOf(request);
            Directory.CreateDirectory(Path.GetDirectoryName(landedTarget)!);
            await File.WriteAllBytesAsync(landedTarget, new byte[8], cancellationToken);

            return new PlacementResult(false, landedTarget, null, request.Mode, landedError);
        }

        if (StrandedRecycledPath is { } stranded)
        {
            return new PlacementResult(false, null, stranded, null, "The old file could not be put back.");
        }

        return Success
            ? new PlacementResult(true, TargetOf(request), null, request.Mode, null)
            : new PlacementResult(false, null, null, null, Error);
    }
}

/// <summary>A cover processor that hands the image straight back, so the existing tests keep seeing
/// exactly the bytes their cover fetcher returned.</summary>
internal sealed class FakeCoverImageProcessor : ICoverImageProcessor
{
    /// <summary>What the next call returns, or <see langword="null"/> to return the image unchanged.</summary>
    public byte[]? Result { get; set; }

    /// <summary>Every image the processor was handed.</summary>
    public List<byte[]> Inputs { get; } = [];

    /// <summary>The last maximum edge it was asked for.</summary>
    public int? MaxEdge { get; private set; }

    /// <inheritdoc />
    public Task<byte[]> PrepareAsync(byte[] image, int maxEdge, CancellationToken cancellationToken)
    {
        Inputs.Add(image);
        MaxEdge = maxEdge;

        return Task.FromResult(Result ?? image);
    }
}

/// <summary>A cover fetcher that returns scripted bytes and records the URLs it was asked for.</summary>
internal sealed class FakeCoverFetcher : ICoverFetcher
{
    /// <summary>A minimal JPEG, which is what the fetcher hands back for any URL.</summary>
    public byte[] Bytes { get; set; } = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];

    /// <summary>Every URL the fetcher was handed.</summary>
    public List<string?> Urls { get; } = [];

    /// <inheritdoc />
    public Task<byte[]?> FetchAsync(string? url, CancellationToken cancellationToken)
    {
        Urls.Add(url);

        return Task.FromResult(url is null ? null : Bytes);
    }
}

/// <summary>A lyrics client that records what it was asked and answers with one scripted lookup.</summary>
internal sealed class FakeLrclibClient : ILrclibClient
{
    /// <summary>The lookup every call returns; a miss unless a test says otherwise.</summary>
    public LyricsLookup Result { get; set; } = new(LyricsLookupStatus.NotFound, null, null, null);

    /// <summary>Every ask, as the track, the artist and the length in seconds it was given.</summary>
    public List<(string TrackName, string ArtistName, int DurationSeconds)> Requests { get; } = [];

    /// <inheritdoc />
    public Task<LyricsLookup> FindAsync(
        string trackName,
        string artistName,
        int durationSeconds,
        CancellationToken cancellationToken)
    {
        Requests.Add((trackName, artistName, durationSeconds));

        return Task.FromResult(Result);
    }
}

/// <summary>A search service that records the next-attempt asks and returns scripted answers.</summary>
internal sealed class FakeSongSearchService : ISongSearchService
{
    /// <summary>What <see cref="GrabBestAsync"/> returns.</summary>
    public long? Next { get; set; }

    /// <summary>Thrown by every <see cref="GrabBestAsync"/> call when set.</summary>
    public Exception? GrabFailure { get; set; }

    /// <summary>Every next-attempt ask, as the run and the attempt it was given.</summary>
    public List<(long SearchRunId, int Attempt)> Grabs { get; } = [];

    /// <summary>Run inside every <see cref="GrabBestAsync"/> call, before it answers.</summary>
    public Func<Task>? OnGrabAsync { get; set; }

    /// <inheritdoc />
    public async Task<long?> GrabBestAsync(long searchRunId, int attempt, CancellationToken cancellationToken)
    {
        Grabs.Add((searchRunId, attempt));

        if (OnGrabAsync is { } hook)
        {
            await hook();
        }

        return GrabFailure is { } failure
            ? throw failure
            : Next;
    }

    /// <inheritdoc />
    public Task<SongSearchResult> SearchAsync(
        long songId,
        SearchTrigger trigger,
        bool grab,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("The import does not search.");

    /// <inheritdoc />
    public Task<long> GrabCandidateAsync(long candidateRecordId, int attempt, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The import grabs through the next attempt only.");

    /// <inheritdoc />
    public Task<SongSearchResult> JudgeAsync(
        long songId,
        IReadOnlyList<Candidate> candidates,
        SearchTrigger trigger,
        bool grab,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("Pushed releases are not part of this test.");
}

/// <summary>An event aggregator that records everything published through it.</summary>
internal sealed class RecordingEventAggregator : IEventAggregator
{
    /// <summary>Every event published, in order.</summary>
    public List<IEvent> Published { get; } = [];

    /// <summary>The published events of one type, in order.</summary>
    public IReadOnlyList<TEvent> Of<TEvent>()
        where TEvent : IEvent => [.. Published.OfType<TEvent>()];

    /// <inheritdoc />
    public Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        Published.Add(message);

        return Task.CompletedTask;
    }
}

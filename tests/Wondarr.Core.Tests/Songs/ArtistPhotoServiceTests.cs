using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Wondarr.Core.Configuration;
using Wondarr.Core.Domain;
using Wondarr.Core.Metadata.Deezer;
using Wondarr.Core.Songs.ArtistImages;
using Xunit;

namespace Wondarr.Core.Tests.Songs;

/// <summary>The Deezer photo cache: what it asks Deezer, what it keeps, and what it does when Deezer fails.</summary>
public sealed class ArtistPhotoServiceTests : IDisposable
{
    private const string RealUrl = "https://cdn-images.dzcdn.net/images/artist/638e69b9caaf9f9f3f8826febea7b543/1000x1000-000000-80-0-0.jpg";
    private const string PlaceholderUrl = "https://cdn-images.dzcdn.net/images/artist//1000x1000-000000-80-0-0.jpg";

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46, 0x49, 0x46, 0, 1, 1, 0];

    private readonly string _config = Path.Combine(Path.GetTempPath(), "wondarr-photo-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly IDeezerClient _deezer = Substitute.For<IDeezerClient>();
    private readonly FakeDownloader _downloader = new();
    private readonly ArtistPhotoGate _gate = new();

    [Fact]
    public async Task Downloads_by_the_deezer_id_and_keeps_the_photo()
    {
        var artist = new Artist { Id = 7, Name = "Daft Punk", DeezerId = 27 };

        _deezer.GetArtistAsync(27, Arg.Any<CancellationToken>()).Returns(Hit(27, "Daft Punk", RealUrl));
        _downloader.Handler = _ => Task.FromResult<DownloadedPhoto?>(Photo());

        var service = Service();
        var first = await service.GetAsync(artist, CancellationToken.None);
        var second = await service.GetAsync(artist, CancellationToken.None);

        first.Should().NotBeNull();
        first!.IsLocal.Should().BeFalse();
        first.ContentType.Should().Be("image/jpeg");
        first.Path.Should().StartWith(Path.Combine(_config, "cache", "artist-images"));
        File.ReadAllBytes(first.Path).Should().Equal(Jpeg);
        second!.Path.Should().Be(first.Path);

        // The second answer came from the cache folder.
        _downloader.Urls.Should().HaveCount(1);
        await _deezer.DidNotReceiveWithAnyArgs().SearchArtistsAsync(default!, default, default);
    }

    [Fact]
    public async Task Finds_the_artist_by_an_exact_name_match_when_there_is_no_deezer_id()
    {
        var artist = new Artist { Id = 8, Name = "Beyoncé" };

        _deezer.SearchArtistsAsync("Beyoncé", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Search(Hit(1, "Beyoncé Tribute Band", PlaceholderUrl), Hit(2, "BEYONCE", RealUrl)));
        _downloader.Handler = _ => Task.FromResult<DownloadedPhoto?>(Photo());

        (await Service().GetAsync(artist, CancellationToken.None)).Should().NotBeNull();

        _downloader.Urls.Should().Equal(RealUrl);
    }

    [Fact]
    public async Task A_search_hit_with_another_name_is_never_taken()
    {
        var artist = new Artist { Id = 9, Name = "Daft Punk" };

        _deezer.SearchArtistsAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Search(Hit(1, "Daft Punk Tribute", RealUrl), Hit(2, "Punk Daft", RealUrl)));

        (await Service().GetAsync(artist, CancellationToken.None)).Should().BeNull();

        _downloader.Urls.Should().BeEmpty();
    }

    [Fact]
    public async Task The_deezer_placeholder_counts_as_no_photo_and_is_remembered()
    {
        var artist = new Artist { Id = 10, Name = "Nobody", DeezerId = 99 };

        _deezer.GetArtistAsync(99, Arg.Any<CancellationToken>()).Returns(Hit(99, "Nobody", PlaceholderUrl));

        var service = Service();

        (await service.GetAsync(artist, CancellationToken.None)).Should().BeNull();
        (await service.GetAsync(artist, CancellationToken.None)).Should().BeNull();
        (await service.GetAsync(artist, CancellationToken.None)).Should().BeNull();

        _downloader.Urls.Should().BeEmpty();

        // A page of posters does not ask Deezer again on every visit.
        await _deezer.Received(1).GetArtistAsync(99, Arg.Any<CancellationToken>());

        // After a week the answer is worth checking again.
        _time.Advance(ArtistPhotoService.NoPhotoLifetime + TimeSpan.FromHours(1));

        await service.GetAsync(artist, CancellationToken.None);

        await _deezer.Received(2).GetArtistAsync(99, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_old_photo_is_refreshed_and_the_new_one_replaces_it()
    {
        var artist = new Artist { Id = 11, Name = "Daft Punk", DeezerId = 27 };

        _deezer.GetArtistAsync(27, Arg.Any<CancellationToken>()).Returns(Hit(27, "Daft Punk", RealUrl));
        _downloader.Handler = _ => Task.FromResult<DownloadedPhoto?>(Photo());

        var service = Service();
        var first = await service.GetAsync(artist, CancellationToken.None);

        File.SetLastWriteTimeUtc(first!.Path, _time.GetUtcNow().UtcDateTime - ArtistPhotoService.PhotoLifetime - TimeSpan.FromDays(1));

        await service.GetAsync(artist, CancellationToken.None);

        _downloader.Urls.Should().HaveCount(2);
        Directory.GetFiles(Path.Combine(_config, "cache", "artist-images")).Should().ContainSingle("a refresh leaves one file and no temporary one");
    }

    [Fact]
    public async Task A_stale_photo_is_still_served_when_the_refresh_fails()
    {
        var artist = new Artist { Id = 12, Name = "Daft Punk", DeezerId = 27 };
        var cached = WriteCached(12, age: ArtistPhotoService.PhotoLifetime + TimeSpan.FromDays(5));

        _deezer.GetArtistAsync(27, Arg.Any<CancellationToken>()).ThrowsAsync(new HttpRequestException("Deezer is down"));

        var served = await Service().GetAsync(artist, CancellationToken.None);

        served.Should().NotBeNull();
        served!.Path.Should().Be(cached);
    }

    [Fact]
    public async Task A_stale_photo_is_still_served_when_the_new_download_is_refused()
    {
        var artist = new Artist { Id = 13, Name = "Daft Punk", DeezerId = 27 };
        var cached = WriteCached(13, age: ArtistPhotoService.PhotoLifetime + TimeSpan.FromDays(5));

        _deezer.GetArtistAsync(27, Arg.Any<CancellationToken>()).Returns(Hit(27, "Daft Punk", RealUrl));
        _downloader.Handler = _ => Task.FromResult<DownloadedPhoto?>(null);

        (await Service().GetAsync(artist, CancellationToken.None))!.Path.Should().Be(cached);
    }

    [Fact]
    public async Task A_deezer_failure_with_nothing_cached_is_no_photo_not_an_exception_and_is_not_retried_at_once()
    {
        var artist = new Artist { Id = 14, Name = "Daft Punk", DeezerId = 27 };

        _deezer.GetArtistAsync(27, Arg.Any<CancellationToken>()).ThrowsAsync(new HttpRequestException("Deezer is down"));

        var service = Service();

        (await service.GetAsync(artist, CancellationToken.None)).Should().BeNull();
        (await service.GetAsync(artist, CancellationToken.None)).Should().BeNull();

        await _deezer.Received(1).GetArtistAsync(27, Arg.Any<CancellationToken>());

        _time.Advance(ArtistPhotoService.FailureBackOff + TimeSpan.FromMinutes(1));

        await service.GetAsync(artist, CancellationToken.None);

        await _deezer.Received(2).GetArtistAsync(27, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stalled_download_hits_the_deadline_and_counts_as_a_failed_attempt()
    {
        var artist = new Artist { Id = 20, Name = "Daft Punk", DeezerId = 27 };

        _deezer.GetArtistAsync(27, Arg.Any<CancellationToken>()).Returns(Hit(27, "Daft Punk", RealUrl));
        _downloader.CancellableHandler = async token =>
        {
            await Task.Delay(Timeout.Infinite, token);

            return null;
        };

        var service = Service(TimeSpan.FromMilliseconds(200));

        (await service.GetAsync(artist, CancellationToken.None)).Should().BeNull();

        // The lock is free again, and the artist is left alone for a while like after any failure.
        (await service.GetAsync(artist, CancellationToken.None)).Should().BeNull();
        _downloader.Urls.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_request_the_browser_gave_up_on_throws_and_is_not_a_failed_attempt()
    {
        var artist = new Artist { Id = 21, Name = "Daft Punk", DeezerId = 27 };
        using var cancelled = new CancellationTokenSource();

        _deezer.GetArtistAsync(27, Arg.Any<CancellationToken>()).Returns(Hit(27, "Daft Punk", RealUrl));
        _downloader.CancellableHandler = async token =>
        {
            await cancelled.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);

            return null;
        };

        var service = Service();
        var first = async () => await service.GetAsync(artist, cancelled.Token);

        await first.Should().ThrowAsync<OperationCanceledException>();

        // No back-off was recorded, so the next request tries again.
        _downloader.CancellableHandler = null;
        _downloader.Handler = _ => Task.FromResult<DownloadedPhoto?>(Photo());

        (await service.GetAsync(artist, CancellationToken.None)).Should().NotBeNull();
        _downloader.Urls.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_refresh_that_finds_no_match_keeps_the_old_photo_and_writes_no_marker()
    {
        var artist = new Artist { Id = 22, Name = "Daft Punk", DeezerId = 27 };
        var cached = WriteCached(22, age: ArtistPhotoService.PhotoLifetime + TimeSpan.FromDays(5));

        _deezer.GetArtistAsync(27, Arg.Any<CancellationToken>()).Returns(Hit(27, "Daft Punk", PlaceholderUrl));

        var service = Service();

        (await service.GetAsync(artist, CancellationToken.None))!.Path.Should().Be(cached);
        (await service.GetAsync(artist, CancellationToken.None))!.Path.Should().Be(cached);

        File.Exists(Path.Combine(_config, "cache", "artist-images", "22.none")).Should().BeFalse();
        File.Exists(cached).Should().BeTrue();

        // Not asked again at once, but asked again later.
        await _deezer.Received(1).GetArtistAsync(27, Arg.Any<CancellationToken>());

        _time.Advance(ArtistPhotoService.NoPhotoLifetime + TimeSpan.FromHours(1));
        await service.GetAsync(artist, CancellationToken.None);

        await _deezer.Received(2).GetArtistAsync(27, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Two_requests_at_once_make_one_download()
    {
        var artist = new Artist { Id = 15, Name = "Daft Punk", DeezerId = 27 };
        var release = new TaskCompletionSource<DownloadedPhoto?>(TaskCreationOptions.RunContinuationsAsynchronously);

        _deezer.GetArtistAsync(27, Arg.Any<CancellationToken>()).Returns(Hit(27, "Daft Punk", RealUrl));
        _downloader.Handler = _ => release.Task;

        var service = Service();
        var first = service.GetAsync(artist, CancellationToken.None);
        var second = service.GetAsync(artist, CancellationToken.None);
        var third = service.GetAsync(artist, CancellationToken.None);

        // Let both waiters reach the lock while the first download is still running.
        await Task.Delay(200);
        release.SetResult(Photo());

        var results = await Task.WhenAll(first, second, third);

        results.Should().OnlyContain(result => result != null);
        results.Select(result => result!.Path).Distinct().Should().ContainSingle();

        _downloader.Urls.Should().HaveCount(1);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_config, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder does no harm.
        }

        GC.SuppressFinalize(this);
    }

    private ArtistPhotoService Service(TimeSpan? lookupTimeout = null) =>
        new(_deezer, _downloader, _gate, new WondarrPaths(_config), _time, NullLogger<ArtistPhotoService>.Instance, lookupTimeout);

    private sealed class FakeDownloader : IArtistPhotoDownloader
    {
        private readonly object _lock = new();

        public List<string> Urls { get; } = [];

        public Func<string, Task<DownloadedPhoto?>> Handler { get; set; } = _ => Task.FromResult<DownloadedPhoto?>(null);

        /// <summary>When set, used instead of <see cref="Handler"/> and given the token the service passes on.</summary>
        public Func<CancellationToken, Task<DownloadedPhoto?>>? CancellableHandler { get; set; }

        public Task<DownloadedPhoto?> DownloadAsync(string url, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                Urls.Add(url);
            }

            return CancellableHandler?.Invoke(cancellationToken) ?? Handler(url);
        }
    }

    private static DownloadedPhoto Photo() => new(Jpeg, new SniffedImage(".jpg", "image/jpeg"));

    private static DeezerArtistSearchHit Hit(long id, string name, string picture) =>
        new() { Id = id, Name = name, PictureXl = picture, PictureBig = picture };

    private static DeezerArtistSearchResult Search(params DeezerArtistSearchHit[] hits) =>
        new() { Data = hits, Total = hits.Length };

    private string WriteCached(long artistId, TimeSpan age)
    {
        var directory = Path.Combine(_config, "cache", "artist-images");

        Directory.CreateDirectory(directory);

        var path = Path.Combine(directory, artistId + ".jpg");

        File.WriteAllBytes(path, Jpeg);
        File.SetLastWriteTimeUtc(path, _time.GetUtcNow().UtcDateTime - age);

        return path;
    }
}

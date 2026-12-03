using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Wondarr.Core.Domain;
using Wondarr.Core.Persistence;
using Wondarr.Core.Songs.ArtistImages;
using Xunit;

namespace Wondarr.Api.Tests;

/// <summary>The artist list and one artist, with the song count the Library UI shows.</summary>
public sealed class ArtistApiTests
{
    private const string ArtistEndpoint = "/api/v1/artist";

    [Fact]
    public async Task The_artist_list_counts_the_songs_credited_to_each_artist()
    {
        using var factory = SongApiTests.FakeProviders();
        using var client = SongApiTests.Authenticated(factory);

        var songId = await SongApiTests.SeedSongAsync(
            factory,
            "Get Lucky",
            "833f00e1-781f-4edd-90e4-e52712618862",
            monitored: true);

        using var listed = await client.GetAsync(new Uri(ArtistEndpoint, UriKind.Relative));
        var artists = await SongApiTests.ReadJsonAsync(listed);

        listed.StatusCode.Should().Be(HttpStatusCode.OK);
        artists.GetArrayLength().Should().Be(1);

        var artist = artists[0];
        var artistId = artist.GetProperty("id").GetInt64();

        artist.GetProperty("name").GetString().Should().Be("Daft Punk");
        artist.GetProperty("sortName").GetString().Should().Be("Daft Punk");
        artist.GetProperty("mbArtistId").ValueKind.Should().Be(JsonValueKind.Null);
        artist.GetProperty("deezerId").ValueKind.Should().Be(JsonValueKind.Null);
        artist.GetProperty("songCount").GetInt32().Should().Be(1);

        using var one = await client.GetAsync(new Uri($"{ArtistEndpoint}/{artistId}", UriKind.Relative));
        var resource = await SongApiTests.ReadJsonAsync(one);

        one.StatusCode.Should().Be(HttpStatusCode.OK);
        resource.GetProperty("id").GetInt64().Should().Be(artistId);
        resource.GetProperty("songCount").GetInt32().Should().Be(1);

        // The song the count came from is really there.
        using var song = await client.GetAsync(new Uri($"/api/v1/song/{songId}", UriKind.Relative));
        song.StatusCode.Should().Be(HttpStatusCode.OK);

        using var missing = await client.GetAsync(new Uri($"{ArtistEndpoint}/{artistId + 1000}", UriKind.Relative));
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Every_artist_endpoint_requires_the_api_key()
    {
        using var factory = SongApiTests.FakeProviders();
        using var client = factory.CreateClient();

        using var listed = await client.GetAsync(new Uri(ArtistEndpoint, UriKind.Relative));
        listed.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var one = await client.GetAsync(new Uri($"{ArtistEndpoint}/1", UriKind.Relative));
        one.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var posters = await client.GetAsync(new Uri($"{ArtistEndpoint}/poster", UriKind.Relative));
        posters.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var image = await client.GetAsync(new Uri($"{ArtistEndpoint}/1/image", UriKind.Relative));
        image.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_poster_list_is_paged_filtered_and_counts_what_the_song_list_shows()
    {
        using var factory = SongApiTests.FakeProviders();
        using var client = SongApiTests.Authenticated(factory);

        await SongApiTests.SeedSongAsync(factory, "Get Lucky", "833f00e1-781f-4edd-90e4-e52712618862", monitored: true);
        await SongApiTests.SeedSongAsync(factory, "Lose Yourself", "933f00e1-781f-4edd-90e4-e52712618862", monitored: false);

        using var listed = await client.GetAsync(new Uri($"{ArtistEndpoint}/poster?page=1&pageSize=10", UriKind.Relative));
        var page = await SongApiTests.ReadJsonAsync(listed);

        listed.StatusCode.Should().Be(HttpStatusCode.OK);
        page.GetProperty("page").GetInt32().Should().Be(1);
        page.GetProperty("pageSize").GetInt32().Should().Be(10);
        page.GetProperty("sortKey").GetString().Should().Be("name");
        page.GetProperty("sortDirection").GetString().Should().Be("ascending");
        page.GetProperty("totalRecords").GetInt32().Should().BeGreaterThan(0);

        var cards = page.GetProperty("records");
        var card = cards[0];
        var artistId = card.GetProperty("id").GetInt64();

        card.GetProperty("name").GetString().Should().Be("Daft Punk");
        card.GetProperty("songCount").GetInt32().Should().BeGreaterThan(0);
        card.GetProperty("missingCount").GetInt32().Should().Be(card.GetProperty("songCount").GetInt32(), "no seeded song has a file");

        // The card's count is the total the song list gives for the artist filter the click applies.
        using var songs = await client.GetAsync(new Uri($"/api/v1/song?artistId={artistId}", UriKind.Relative));
        var songPage = await SongApiTests.ReadJsonAsync(songs);

        songPage.GetProperty("totalRecords").GetInt32().Should().Be(card.GetProperty("songCount").GetInt32());

        // A filter reaches the posters: nothing has a file.
        using var withFile = await client.GetAsync(new Uri($"{ArtistEndpoint}/poster?hasFile=true", UriKind.Relative));
        var none = await SongApiTests.ReadJsonAsync(withFile);

        none.GetProperty("totalRecords").GetInt32().Should().Be(0);
        none.GetProperty("records").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task The_song_list_can_be_grouped_by_artist()
    {
        using var factory = SongApiTests.FakeProviders();
        using var client = SongApiTests.Authenticated(factory);

        await SongApiTests.SeedSongAsync(factory, "Get Lucky", "833f00e1-781f-4edd-90e4-e52712618862", monitored: true);

        using var grouped = await client.GetAsync(new Uri("/api/v1/song?groupByArtist=true&sortKey=title", UriKind.Relative));

        grouped.StatusCode.Should().Be(HttpStatusCode.OK);
        (await SongApiTests.ReadJsonAsync(grouped)).GetProperty("totalRecords").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task The_image_is_a_local_picture_when_there_is_one_and_404_when_there_is_none()
    {
        var photos = Substitute.For<IArtistPhotoService>();

        photos.GetAsync(Arg.Any<Artist>(), Arg.Any<CancellationToken>()).Returns((ArtistImageFile?)null);

        using var factory = SongApiTests.FakeProviders(configure: services => services.AddSingleton(photos));
        using var client = SongApiTests.Authenticated(factory);
        var root = Path.Combine(Path.GetTempPath(), "wondarr-api-art-" + Guid.NewGuid().ToString("N"));

        try
        {
            var songId = await SongApiTests.SeedSongAsync(factory, "Get Lucky", "833f00e1-781f-4edd-90e4-e52712618862", monitored: true);
            var artistId = await PutFileInAsync(factory, songId, root);

            using var none = await client.GetAsync(new Uri($"{ArtistEndpoint}/{artistId}/image", UriKind.Relative));

            none.StatusCode.Should().Be(HttpStatusCode.NotFound);

            await File.WriteAllBytesAsync(
                Path.Combine(root, "Daft Punk", "artist.jpg"),
                [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46, 0x49, 0x46, 0, 1, 1, 0]);

            using var found = await client.GetAsync(new Uri($"{ArtistEndpoint}/{artistId}/image", UriKind.Relative));

            found.StatusCode.Should().Be(HttpStatusCode.OK);
            found.Content.Headers.ContentType!.MediaType.Should().Be("image/jpeg");
            found.Headers.CacheControl!.NoCache.Should().BeTrue();

            using var unknown = await client.GetAsync(new Uri($"{ArtistEndpoint}/{artistId + 1000}/image", UriKind.Relative));

            unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);

            // preferLocal=false asks Deezer's photo first, and still falls back to the local picture.
            using var deezerFirst = await client.GetAsync(new Uri($"{ArtistEndpoint}/{artistId}/image?preferLocal=false", UriKind.Relative));

            deezerFirst.StatusCode.Should().Be(HttpStatusCode.OK);
            await photos.Received().GetAsync(Arg.Any<Artist>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    /// <summary>Gives the seeded song a file under a library rooted at <paramref name="root"/>; returns the artist's id.</summary>
    private static async Task<long> PutFileInAsync(WondarrAppFactory factory, long songId, string root)
    {
        using var scope = factory.Services.CreateScope();
        await using var context = scope.ServiceProvider.GetRequiredService<WondarrDbContext>();

        var directory = Path.Combine(root, "Daft Punk", "Random Access Memories");

        Directory.CreateDirectory(directory);

        var file = Path.Combine(directory, "01.flac");

        await File.WriteAllBytesAsync(file, [1, 2, 3]);

        var library = await context.Libraries.SingleAsync(row => row.Id == SeedData.DefaultLibraryId);

        library.RootPath = root;

        var song = await context.Songs.SingleAsync(row => row.Id == songId);

        song.File = new SongFile
        {
            Path = file,
            Codec = "flac",
            Container = "flac",
            Size = 3,
            QualityId = 36,
            SourceType = "soulseek",
        };

        await context.SaveChangesAsync();

        return song.PrimaryArtistId;
    }
}

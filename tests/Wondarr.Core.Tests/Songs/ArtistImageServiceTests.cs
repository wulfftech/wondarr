using ATL;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Wondarr.Core.Domain;
using Wondarr.Core.Persistence;
using Wondarr.Core.Songs.ArtistImages;
using Wondarr.Core.Tests.Configuration;
using Wondarr.Core.Tests.Persistence;
using Wondarr.Core.Tests.Tagging;
using Xunit;

namespace Wondarr.Core.Tests.Songs;

/// <summary>Which picture an artist gets, in which order, over a real migrated SQLite database.</summary>
public sealed class ArtistImageServiceTests : IDisposable
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46, 0x49, 0x46, 0, 1, 1, 0];

    private readonly SqliteTestDatabase _database = new();
    private readonly FakeTimeProvider _time = new();
    private readonly string _base = Path.Combine(Path.GetTempPath(), "wondarr-img-" + Guid.NewGuid().ToString("N"));
    private readonly IArtistPhotoService _photos = Substitute.For<IArtistPhotoService>();

    [Fact]
    public async Task Prefer_local_order_is_artist_picture_then_album_cover_then_deezer()
    {
        await using var context = await ContextAsync();
        var artist = await AddArtistWithSongAsync(context, "Daft Punk", "Discovery");
        var service = new ArtistImageService(context, _photos);
        var cover = Path.Combine(_base, "Daft Punk", "Discovery", "cover.jpg");
        var picture = Path.Combine(_base, "Daft Punk", "artist.jpg");

        _photos.GetAsync(Arg.Any<Artist>(), Arg.Any<CancellationToken>())
            .Returns(new ArtistImageFile("/cache/deezer.jpg", "image/jpeg", IsLocal: false));

        // Nothing on disk: Deezer.
        (await service.FindAsync(artist.Id, preferLocal: true, CancellationToken.None))!.Path.Should().Be("/cache/deezer.jpg");

        // An album cover beats Deezer.
        File.WriteAllBytes(cover, Jpeg);
        var coverResult = await service.FindAsync(artist.Id, preferLocal: true, CancellationToken.None);

        coverResult!.Path.Should().Be(cover);
        coverResult.IsLocal.Should().BeTrue();

        // An artist picture beats the cover.
        File.WriteAllBytes(picture, Jpeg);
        (await service.FindAsync(artist.Id, preferLocal: true, CancellationToken.None))!.Path.Should().Be(picture);
    }

    [Fact]
    public async Task Without_prefer_local_deezer_comes_first_then_the_artist_picture_then_the_cover()
    {
        await using var context = await ContextAsync();
        var artist = await AddArtistWithSongAsync(context, "Daft Punk", "Discovery");
        var service = new ArtistImageService(context, _photos);
        var cover = Path.Combine(_base, "Daft Punk", "Discovery", "cover.jpg");
        var picture = Path.Combine(_base, "Daft Punk", "artist.jpg");

        File.WriteAllBytes(cover, Jpeg);
        File.WriteAllBytes(picture, Jpeg);

        _photos.GetAsync(Arg.Any<Artist>(), Arg.Any<CancellationToken>())
            .Returns(new ArtistImageFile("/cache/deezer.jpg", "image/jpeg", IsLocal: false));

        (await service.FindAsync(artist.Id, preferLocal: false, CancellationToken.None))!.Path.Should().Be("/cache/deezer.jpg");

        // Deezer has none: the local ones, the artist picture first.
        _photos.GetAsync(Arg.Any<Artist>(), Arg.Any<CancellationToken>()).Returns((ArtistImageFile?)null);

        (await service.FindAsync(artist.Id, preferLocal: false, CancellationToken.None))!.Path.Should().Be(picture);

        File.Delete(picture);

        (await service.FindAsync(artist.Id, preferLocal: false, CancellationToken.None))!.Path.Should().Be(cover);
    }

    [Fact]
    public async Task Local_art_found_means_deezer_is_not_asked_when_local_is_preferred()
    {
        await using var context = await ContextAsync();
        var artist = await AddArtistWithSongAsync(context, "Daft Punk", "Discovery");

        File.WriteAllBytes(Path.Combine(_base, "Daft Punk", "artist.jpg"), Jpeg);

        await new ArtistImageService(context, _photos).FindAsync(artist.Id, preferLocal: true, CancellationToken.None);

        await _photos.DidNotReceiveWithAnyArgs().GetAsync(default!, default);
    }

    [Fact]
    public async Task A_song_file_directly_in_the_library_root_gets_no_local_art()
    {
        await using var context = await ContextAsync();
        var artist = await AddArtistWithSongAsync(context, "Daft Punk", "Discovery", fileInRoot: true);

        File.WriteAllBytes(Path.Combine(_base, "folder.jpg"), Jpeg);
        File.WriteAllBytes(Path.Combine(_base, "cover.jpg"), Jpeg);
        File.WriteAllBytes(Path.Combine(_base, "artist.jpg"), Jpeg);

        (await new ArtistImageService(context, _photos).FindAsync(artist.Id, preferLocal: true, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task A_reference_library_root_counts_as_a_place_to_look()
    {
        await using var context = await ContextAsync();
        var artist = await AddArtistWithSongAsync(context, "Daft Punk", "Discovery", inLibrary: false);

        // The song's file lives in a reference folder, which is not a library's root.
        context.ReferenceLibraries.Add(new ReferenceLibrary { Name = "Old", RootPath = _base });
        await context.SaveChangesAsync();

        File.WriteAllBytes(Path.Combine(_base, "Daft Punk", "artist.jpg"), Jpeg);

        (await new ArtistImageService(context, _photos).FindAsync(artist.Id, preferLocal: true, CancellationToken.None))!
            .Path.Should().EndWith("artist.jpg");
    }

    [Fact]
    public async Task A_file_outside_every_library_and_reference_folder_gets_no_local_art()
    {
        await using var context = await ContextAsync();
        var artist = await AddArtistWithSongAsync(context, "Daft Punk", "Discovery", inLibrary: false);

        File.WriteAllBytes(Path.Combine(_base, "Daft Punk", "artist.jpg"), Jpeg);

        (await new ArtistImageService(context, _photos).FindAsync(artist.Id, preferLocal: true, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task A_library_folder_that_does_not_exist_is_no_art_and_not_an_error()
    {
        await using var context = await ContextAsync();
        var artist = await AddArtistWithSongAsync(context, "Daft Punk", "Discovery");

        Directory.Delete(_base, recursive: true);

        (await new ArtistImageService(context, _photos).FindAsync(artist.Id, preferLocal: true, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task An_unknown_artist_has_no_image()
    {
        await using var context = await ContextAsync();

        (await new ArtistImageService(context, _photos).FindAsync(9999, preferLocal: true, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task Only_the_songs_the_artist_is_primary_on_decide_where_to_look()
    {
        await using var context = await ContextAsync();
        var daft = await AddArtistWithSongAsync(context, "Daft Punk", "Discovery");
        var guest = new Artist { Name = "Pharrell Williams", SortName = "Williams, Pharrell" };

        context.SongArtists.Add(new SongArtist
        {
            Song = await context.Songs.SingleAsync(),
            Artist = guest,
            Role = ArtistRole.Featured,
            Position = 2,
        });
        await context.SaveChangesAsync();

        Directory.CreateDirectory(Path.Combine(_base, "Pharrell Williams"));
        File.WriteAllBytes(Path.Combine(_base, "Pharrell Williams", "artist.jpg"), Jpeg);
        File.WriteAllBytes(Path.Combine(_base, "Daft Punk", "artist.jpg"), Jpeg);

        // The guest has no song of its own: no local art, so Deezer's answer (none here) is what it gets.
        _photos.GetAsync(Arg.Any<Artist>(), Arg.Any<CancellationToken>()).Returns((ArtistImageFile?)null);

        (await new ArtistImageService(context, _photos).FindAsync(guest.Id, preferLocal: true, CancellationToken.None))
            .Should().BeNull();
        (await new ArtistImageService(context, _photos).FindAsync(daft.Id, preferLocal: true, CancellationToken.None))!
            .Path.Should().Be(Path.Combine(_base, "Daft Punk", "artist.jpg"));
    }

    [Fact]
    public async Task A_cover_inside_a_song_file_comes_after_a_cover_file_and_before_deezer()
    {
        await using var context = await ContextAsync();
        using var config = new TemporaryConfigDirectory();
        var artist = await AddArtistWithSongAsync(context, "Daft Punk", "Discovery");
        var service = new ArtistImageService(context, _photos, embedded: new ArtistEmbeddedCovers(config.Paths));

        _photos.GetAsync(Arg.Any<Artist>(), Arg.Any<CancellationToken>())
            .Returns(new ArtistImageFile("/cache/deezer.jpg", "image/jpeg", IsLocal: false));

        // The song file is not audio at all: Deezer.
        (await service.FindAsync(artist.Id, preferLocal: true, CancellationToken.None))!.Path.Should().Be("/cache/deezer.jpg");

        await PutCoverInSongAsync(context);

        var inside = await service.FindAsync(artist.Id, preferLocal: true, CancellationToken.None);

        inside!.IsLocal.Should().BeTrue();
        inside.ContentType.Should().Be("image/jpeg");
        File.ReadAllBytes(inside.Path).Should().Equal(TestMedia.CoverJpeg);
        inside.Path.Should().StartWith(config.Paths.ConfigDir, "nothing is written beside the music");
        (await service.FindAsync(artist.Id, preferLocal: false, CancellationToken.None))!.Path.Should().Be("/cache/deezer.jpg");

        var cover = Path.Combine(_base, "Daft Punk", "Discovery", "cover.jpg");

        File.WriteAllBytes(cover, Jpeg);
        (await service.FindAsync(artist.Id, preferLocal: true, CancellationToken.None))!.Path.Should().Be(cover);
    }

    [Fact]
    public async Task A_changed_song_file_replaces_the_copy_of_its_cover()
    {
        await using var context = await ContextAsync();
        using var config = new TemporaryConfigDirectory();
        var artist = await AddArtistWithSongAsync(context, "Daft Punk", "Discovery");
        var service = new ArtistImageService(context, _photos, embedded: new ArtistEmbeddedCovers(config.Paths));
        var file = await PutCoverInSongAsync(context);
        var first = (await service.FindAsync(artist.Id, preferLocal: true, CancellationToken.None))!.Path;

        (await service.FindAsync(artist.Id, preferLocal: true, CancellationToken.None))!.Path.Should().Be(first);

        File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddMinutes(5));

        var second = (await service.FindAsync(artist.Id, preferLocal: true, CancellationToken.None))!.Path;

        second.Should().NotBe(first);
        File.Exists(first).Should().BeFalse();
    }

    /// <summary>Makes the one song's file a real MP3 that holds a front cover.</summary>
    private async Task<string> PutCoverInSongAsync(WondarrDbContext context)
    {
        using var media = new TestMedia();
        var song = await context.Songs.Include(row => row.File).SingleAsync();
        var file = Path.Combine(_base, "Daft Punk", "Discovery", "01.mp3");

        File.Copy(media.Copy("tone-320.mp3"), file);

        var track = new Track(file);

        track.EmbeddedPictures.Add(PictureInfo.fromBinaryData(TestMedia.CoverJpeg, PictureInfo.PIC_TYPE.Front));
        track.Save().Should().BeTrue();
        song.File!.Path = file;
        await context.SaveChangesAsync();

        return file;
    }

    public void Dispose()
    {
        _database.Dispose();

        try
        {
            Directory.Delete(_base, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder does no harm.
        }

        GC.SuppressFinalize(this);
    }

    private async Task<WondarrDbContext> ContextAsync()
    {
        await _database.MigrateAsync(_time);
        Directory.CreateDirectory(_base);

        return _database.CreateContext(_time);
    }

    /// <summary>
    /// Adds an artist and one song of theirs whose file sits at <c>&lt;base&gt;/&lt;artist&gt;/&lt;album&gt;/01.flac</c>, with the
    /// default library rooted at the base folder (or elsewhere when <paramref name="inLibrary"/> is false).
    /// </summary>
    private async Task<Artist> AddArtistWithSongAsync(
        WondarrDbContext context,
        string name,
        string album,
        bool fileInRoot = false,
        bool inLibrary = true)
    {
        var library = await context.Libraries.SingleAsync(row => row.Id == SeedData.DefaultLibraryId);

        library.RootPath = inLibrary ? _base : Path.Combine(_base, "elsewhere-root");

        var artist = new Artist { Name = name, SortName = name };
        var directory = fileInRoot ? _base : Path.Combine(_base, name, album);

        Directory.CreateDirectory(directory);

        var file = Path.Combine(directory, "01.flac");

        File.WriteAllBytes(file, [1, 2, 3]);

        var song = new Song
        {
            Title = "One",
            ArtistCredit = name,
            PrimaryArtist = artist,
            QualityProfileId = SeedData.StandardProfileId,
            LibraryId = SeedData.DefaultLibraryId,
            AddedBy = "test",
            File = new SongFile
            {
                Path = file,
                Codec = "flac",
                Container = "flac",
                Size = 3,
                QualityId = 36,
                SourceType = "soulseek",
            },
        };

        song.Artists.Add(new SongArtist { Artist = artist, Role = ArtistRole.Main, Position = 1 });
        context.Songs.Add(song);
        await context.SaveChangesAsync();

        return artist;
    }
}

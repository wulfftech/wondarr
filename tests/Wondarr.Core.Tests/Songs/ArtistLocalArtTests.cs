using FluentAssertions;
using Wondarr.Core.Songs.ArtistImages;
using Xunit;

namespace Wondarr.Core.Tests.Songs;

/// <summary>Artwork found beside the music: where it is looked for, and where it is never looked for.</summary>
public sealed class ArtistLocalArtTests : IDisposable
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, 0x4A, 0x46, 0x49, 0x46, 0, 1, 1, 0];

    private readonly string _base = Path.Combine(Path.GetTempPath(), "wondarr-art-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Finds_the_picture_in_the_folder_named_for_the_artist()
    {
        var root = Folder("music");
        var song = Song(root, "Beyoncé", "Lemonade", "01.flac");

        File.WriteAllBytes(Path.Combine(root, "Beyoncé", "artist.jpg"), Jpeg);

        // The folder name and the artist's name are compared after folding: case and accents do not matter.
        var found = ArtistLocalArt.FindArtistPicture("BEYONCE", [root], [new ArtistSongFile(song, false)]);

        found.Should().NotBeNull();
        found!.Path.Should().Be(Path.Combine(root, "Beyoncé", "artist.jpg"));
        found.ContentType.Should().Be("image/jpeg");
    }

    [Theory]
    [InlineData("AC/DC", "AC+DC")]
    [InlineData("The Beatles", "Beatles, The")]
    [InlineData("Beyoncé", "Beyonce")]
    [InlineData("Daft Punk", "daft punk")]
    public void Finds_the_picture_in_the_folder_name_the_organiser_gives_the_artist(string artist, string folderName)
    {
        var root = Folder("music");
        var song = Song(root, folderName, "Album", "01.flac");

        File.WriteAllBytes(Path.Combine(root, folderName, "artist.jpg"), Jpeg);

        ArtistLocalArt.FindArtistPicture(artist, [root], [new ArtistSongFile(song, false)])!.Path
            .Should().Be(Path.Combine(root, folderName, "artist.jpg"));
    }

    [Fact]
    public void The_names_come_from_the_naming_code_and_include_the_raw_name()
    {
        var names = ArtistLocalArt.FolderNames("AC/DC");

        names.Should().Contain(ArtistLocalArt.Fold("AC/DC"));
        names.Should().Contain(ArtistLocalArt.Fold("AC+DC"));
    }

    [Fact]
    public void Prefers_artist_over_poster_over_folder()
    {
        var root = Folder("music");
        var song = Song(root, "Daft Punk", "Discovery", "01.flac");
        var artistFolder = Path.Combine(root, "Daft Punk");

        File.WriteAllBytes(Path.Combine(artistFolder, "folder.jpg"), Jpeg);
        File.WriteAllBytes(Path.Combine(artistFolder, "poster.jpg"), Jpeg);

        ArtistLocalArt.FindArtistPicture("Daft Punk", [root], [new ArtistSongFile(song, false)])!.Path
            .Should().EndWith("poster.jpg");

        File.WriteAllBytes(Path.Combine(artistFolder, "artist.jpg"), Jpeg);

        ArtistLocalArt.FindArtistPicture("Daft Punk", [root], [new ArtistSongFile(song, false)])!.Path
            .Should().EndWith("artist.jpg");
    }

    [Fact]
    public void A_song_directly_in_the_root_finds_no_art_even_with_a_folder_jpg_in_the_root()
    {
        var root = Folder("music");
        var song = Path.Combine(root, "loose.flac");

        File.WriteAllBytes(song, [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(root, "folder.jpg"), Jpeg);
        File.WriteAllBytes(Path.Combine(root, "cover.jpg"), Jpeg);
        File.WriteAllBytes(Path.Combine(root, "artist.jpg"), Jpeg);

        var songs = new[] { new ArtistSongFile(song, false) };

        ArtistLocalArt.FindArtistPicture("Anyone", [root], songs).Should().BeNull();
        ArtistLocalArt.FindAlbumCover([root], songs).Should().BeNull();
    }

    [Fact]
    public void A_root_that_is_named_like_the_artist_is_not_the_artists_folder()
    {
        var root = Folder("Daft Punk");
        var song = Song(root, "Homework", "01.flac");

        File.WriteAllBytes(Path.Combine(root, "artist.jpg"), Jpeg);
        File.WriteAllBytes(Path.Combine(root, "folder.jpg"), Jpeg);

        ArtistLocalArt.FindArtistPicture("Daft Punk", [root], [new ArtistSongFile(song, false)]).Should().BeNull();
    }

    [Fact]
    public void A_folder_that_is_not_the_artists_is_ignored()
    {
        var root = Folder("music");
        var song = Song(root, "Compilations", "Hits 2001", "01.flac");

        File.WriteAllBytes(Path.Combine(root, "Compilations", "artist.jpg"), Jpeg);
        File.WriteAllBytes(Path.Combine(root, "Compilations", "folder.jpg"), Jpeg);

        ArtistLocalArt.FindArtistPicture("Daft Punk", [root], [new ArtistSongFile(song, false)]).Should().BeNull();
    }

    [Fact]
    public void Nothing_outside_a_root_is_read()
    {
        var root = Folder("music");
        var elsewhere = Folder("elsewhere");
        var song = Song(elsewhere, "Daft Punk", "Discovery", "01.flac");

        File.WriteAllBytes(Path.Combine(elsewhere, "Daft Punk", "artist.jpg"), Jpeg);
        File.WriteAllBytes(Path.Combine(elsewhere, "Daft Punk", "Discovery", "cover.jpg"), Jpeg);

        var songs = new[] { new ArtistSongFile(song, false) };

        ArtistLocalArt.FindArtistPicture("Daft Punk", [root], songs).Should().BeNull();
        ArtistLocalArt.FindAlbumCover([root], songs).Should().BeNull();
    }

    [Fact]
    public void A_missing_or_unmounted_library_is_no_art_and_not_an_error()
    {
        var root = Path.Combine(_base, "not-mounted");
        var song = Path.Combine(root, "Daft Punk", "Discovery", "01.flac");
        var songs = new[] { new ArtistSongFile(song, false) };

        ArtistLocalArt.FindArtistPicture("Daft Punk", [root], songs).Should().BeNull();
        ArtistLocalArt.FindAlbumCover([root], songs).Should().BeNull();
    }

    [Fact]
    public void An_album_cover_comes_from_the_songs_own_folder_and_prefers_a_plain_album_to_various_artists()
    {
        var root = Folder("music");
        var compilation = Song(root, "Various Artists", "Now 5", "01.flac");
        var album = Song(root, "Daft Punk", "Discovery", "01.flac");

        File.WriteAllBytes(Path.Combine(root, "Various Artists", "Now 5", "cover.jpg"), Jpeg);
        File.WriteAllBytes(Path.Combine(root, "Daft Punk", "Discovery", "folder.jpg"), Jpeg);

        var songs = new[] { new ArtistSongFile(compilation, true), new ArtistSongFile(album, false) };

        var first = ArtistLocalArt.FindAlbumCover([root], songs);
        var second = ArtistLocalArt.FindAlbumCover([root], songs.Reverse().ToArray());

        first!.Path.Should().Be(Path.Combine(root, "Daft Punk", "Discovery", "folder.jpg"));
        second!.Path.Should().Be(first.Path, "the choice does not depend on the order the songs come in");
    }

    [Fact]
    public void A_various_artists_cover_is_used_when_it_is_the_only_one()
    {
        var root = Folder("music");
        var compilation = Song(root, "Various Artists", "Now 5", "01.flac");

        File.WriteAllBytes(Path.Combine(root, "Various Artists", "Now 5", "cover.png"), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0]);

        var found = ArtistLocalArt.FindAlbumCover([root], [new ArtistSongFile(compilation, true)]);

        found!.ContentType.Should().Be("image/png");
    }

    [Fact]
    public void A_file_that_is_not_an_image_is_not_served()
    {
        var root = Folder("music");
        var song = Song(root, "Daft Punk", "Discovery", "01.flac");

        File.WriteAllText(Path.Combine(root, "Daft Punk", "artist.jpg"), "this is not a picture at all");

        ArtistLocalArt.FindArtistPicture("Daft Punk", [root], [new ArtistSongFile(song, false)]).Should().BeNull();
    }

    [Fact]
    public void A_link_that_points_outside_every_root_is_not_followed()
    {
        var root = Folder("music");
        var secret = Folder("secret");
        var song = Song(root, "Daft Punk", "Discovery", "01.flac");

        File.WriteAllBytes(Path.Combine(secret, "photo.jpg"), Jpeg);

        try
        {
            File.CreateSymbolicLink(Path.Combine(root, "Daft Punk", "artist.jpg"), Path.Combine(secret, "photo.jpg"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // This machine may not let a test make links; the rule is covered where it can.
            return;
        }

        ArtistLocalArt.FindArtistPicture("Daft Punk", [root], [new ArtistSongFile(song, false)]).Should().BeNull();
    }

    [Fact]
    public void The_number_of_folders_looked_at_is_capped()
    {
        var root = Folder("music");
        var songs = new List<ArtistSongFile>();

        for (var index = 0; index < ArtistLocalArt.MaxFolders + 10; index++)
        {
            songs.Add(new ArtistSongFile(Song(root, $"Artist {index:D3}", "Album", "01.flac"), false));
        }

        // Only the last folder has a cover; it is beyond the cap, so it is not reached.
        File.WriteAllBytes(Path.Combine(root, $"Artist {ArtistLocalArt.MaxFolders + 9:D3}", "Album", "cover.jpg"), Jpeg);

        ArtistLocalArt.FindAlbumCover([root], songs).Should().BeNull();
    }

    public void Dispose()
    {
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

    private string Folder(string name)
    {
        var path = Path.Combine(_base, name);

        Directory.CreateDirectory(path);

        return path;
    }

    /// <summary>Makes the folders for a song file under <paramref name="root"/> and returns the file's path.</summary>
    private static string Song(string root, params string[] parts)
    {
        var directory = Path.Combine([root, .. parts[..^1]]);

        Directory.CreateDirectory(directory);

        var file = Path.Combine(directory, parts[^1]);

        File.WriteAllBytes(file, [1, 2, 3]);

        return file;
    }
}

using FluentAssertions;
using NSubstitute;
using Wondarr.Core.Albums;
using Wondarr.Core.Domain;
using Wondarr.Core.Identity;
using Wondarr.Core.Metadata.Deezer;
using Wondarr.Core.Persistence;
using Wondarr.Core.Requests;
using Wondarr.Core.Tests.Persistence;
using Xunit;
using static Wondarr.Core.Tests.Requests.RequestTestData;

namespace Wondarr.Core.Tests.Requests;

/// <summary>What a request names: a song, an album's tracks, and an artist's ten most played songs.</summary>
public sealed class RequestTargetResolverTests : IDisposable
{
    private static readonly CancellationToken Token = CancellationToken.None;

    private readonly SqliteTestDatabase _database = new();
    private readonly IIdentityResolver _identities = Substitute.For<IIdentityResolver>();
    private readonly IAlbumService _albums = Substitute.For<IAlbumService>();
    private readonly IDeezerClient _deezer = Substitute.For<IDeezerClient>();

    public void Dispose() => _database.Dispose();

    [Fact]
    public async Task An_artist_is_their_ten_most_played_songs_with_each_title_once()
    {
        await using var context = await OpenAsync();
        Artist(
            [Track(1, "Glasshouse"), Track(2, "Glasshouse (Live)", "Glasshouse"),
                .. Enumerable.Range(3, 12).Select(number => Track(number, "Song " + number))]);

        var target = await Resolver(context).ResolveAsync(MusicRequestKind.Artist, "deezer", "9", Token);

        target!.Title.Should().Be("The Tin Meridians");
        target.ArtistCredit.Should().BeNull();
        target.Songs.Select(song => song.DeezerId).Should().Equal(1, 3, 4, 5, 6, 7, 8, 9, 10, 11);
    }

    [Fact]
    public async Task An_artist_with_fewer_songs_gets_those_and_one_with_none_is_not_found()
    {
        await using var context = await OpenAsync();
        Artist([Track(1, "Glasshouse"), Track(2, "Low Water")]);
        (await Resolver(context).ResolveAsync(MusicRequestKind.Artist, "deezer", "9", Token))!.Songs.Should().HaveCount(2);

        Artist([]);
        (await Resolver(context).ResolveAsync(MusicRequestKind.Artist, "deezer", "9", Token)).Should().BeNull();
    }

    [Fact]
    public async Task A_top_song_the_library_holds_under_a_musicbrainz_id_is_recognised_by_artist_and_title()
    {
        await using var context = await OpenAsync();
        var held = await AddSongAsync(context, "Glasshouse", "Tin Meridians", mbid: Mbid, withFile: true);
        await AddSongAsync(context, "Low Water", "Somebody Else", mbid: OtherMbid, withFile: true);
        Artist([Track(1, "Glasshouse"), Track(2, "Low Water")]);

        var target = await Resolver(context).ResolveAsync(MusicRequestKind.Artist, "deezer", "9", Token);

        target!.Songs.Select(song => song.HeldSongId).Should().Equal(held.Id, null);
    }

    [Fact]
    public async Task An_album_takes_its_default_release_and_marks_what_is_held()
    {
        await using var context = await OpenAsync();
        var held = await AddSongAsync(context, "Two", mbid: OtherMbid);
        await AddSongAsync(context, "Three", deezerId: 3, monitored: false);
        _albums.GetReleasesAsync(Mbid, Token).Returns(
        [
            new AlbumRelease { Id = "first", Title = "Glasshouse (Deluxe)" },
            new AlbumRelease { Id = "chosen", Title = "Glasshouse", IsDefault = true },
        ]);
        _albums.GetTracklistAsync(new AlbumRef("musicbrainz", "chosen"), Token).Returns(
        [
            AlbumTrack(1, "One", Mbid),
            AlbumTrack(2, "Two", OtherMbid.ToUpperInvariant()),
            AlbumTrack(3, "Three", null, 3),
            AlbumTrack(4, "No id", null),
        ]);

        var target = await Resolver(context).ResolveAsync(MusicRequestKind.Album, "musicbrainz", Mbid, Token);

        (target!.ReleaseId, target.Title, target.ArtistCredit).Should().Be(("chosen", "Glasshouse", "The Tin Meridians"));
        target.Songs.Select(song => (song.Title, song.HeldSongId, song.HasFile)).Should().Equal(
            ("One", null, false),
            ("Two", held.Id, false),
            ("Three", null, false));
    }

    [Fact]
    public async Task A_song_is_read_from_its_provider_and_an_unknown_one_is_not_found()
    {
        await using var context = await OpenAsync();
        _identities.GetIdentityAsync(null, 42, Token).Returns(new SongIdentity
        {
            Source = "deezer",
            DeezerId = 42,
            Title = "Inkwell",
            ArtistCredit = "Nina Quillfeather",
        });

        var target = await Resolver(context).ResolveAsync(MusicRequestKind.Song, "deezer", "42", Token);

        (target!.Title, target.ArtistCredit).Should().Be(("Inkwell", "Nina Quillfeather"));
        target.Songs.Should().Equal(new RequestTargetSong("Inkwell", null, 42));
        (await Resolver(context).ResolveAsync(MusicRequestKind.Song, "deezer", "43", Token)).Should().BeNull();
    }

    private void Artist(IReadOnlyList<DeezerTrack> top)
    {
        _deezer.GetArtistAsync(9, Token).Returns(new DeezerArtistSearchHit { Id = 9, Name = "The Tin Meridians" });
        _deezer.GetArtistTopAsync(9, RequestTargetResolver.ArtistTopRead, Token).Returns(new DeezerTrackPage { Data = top });
    }

    private static DeezerTrack Track(long id, string title, string? shortTitle = null) =>
        new() { Id = id, Title = title, TitleShort = shortTitle };

    private static AlbumTrack AlbumTrack(int position, string title, string? mbid, long? deezerId = null) => new()
    {
        Disc = 1,
        Position = position,
        Title = title,
        ArtistCredit = "The Tin Meridians",
        MbRecordingId = mbid,
        DeezerTrackId = deezerId,
    };

    private RequestTargetResolver Resolver(WondarrDbContext context) => new(context, _identities, _albums, _deezer);

    private async Task<WondarrDbContext> OpenAsync()
    {
        await _database.MigrateAsync(TimeProvider.System);

        return _database.CreateContext(TimeProvider.System);
    }
}

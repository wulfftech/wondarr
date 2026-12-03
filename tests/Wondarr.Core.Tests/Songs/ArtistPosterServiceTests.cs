using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Wondarr.Core.Domain;
using Wondarr.Core.Paging;
using Wondarr.Core.Persistence;
using Wondarr.Core.Songs;
using Wondarr.Core.Tests.Persistence;
using Xunit;

namespace Wondarr.Core.Tests.Songs;

/// <summary>The poster view's artist cards over a real migrated SQLite database.</summary>
public sealed class ArtistPosterServiceTests : IDisposable
{
    private readonly SqliteTestDatabase _database = new();
    private readonly FakeTimeProvider _time = new();

    [Fact]
    public async Task One_card_per_primary_artist_by_sort_name_then_id()
    {
        await using var context = await ContextAsync();
        var williams = Artist("Pharrell Williams", "Williams, Pharrell");
        var daft = Artist("Daft Punk", "Daft Punk");
        var twin = Artist("Daft Punk Tribute", "Daft Punk");
        var guestOnly = Artist("Nile Rodgers", "Rodgers, Nile");

        await AddSongAsync(context, "Get Lucky", daft, featured: [guestOnly]);
        await AddSongAsync(context, "Happy", williams);
        await AddSongAsync(context, "Tribute", twin);

        var page = await PostersAsync(context, new SongListFilter());

        page.TotalRecords.Should().Be(3);
        page.Records.Select(card => card.Name).Should().Equal("Daft Punk", "Daft Punk Tribute", "Pharrell Williams");
        page.Records.Select(card => card.Name).Should().NotContain("Nile Rodgers", "a guest who is never the primary artist has no card");
    }

    [Fact]
    public async Task Counts_are_what_the_artist_filter_shows_featured_credits_included()
    {
        await using var context = await ContextAsync();
        var daft = Artist("Daft Punk", "Daft Punk");
        var pharrell = Artist("Pharrell Williams", "Williams, Pharrell");
        var justice = Artist("Justice", "Justice");

        await AddSongAsync(context, "Get Lucky", daft, featured: [pharrell], fileQuality: SongSeed.HighQuality);
        await AddSongAsync(context, "Lose Yourself", daft, featured: [pharrell]);
        await AddSongAsync(context, "Happy", pharrell, fileQuality: SongSeed.LowQuality);
        await AddSongAsync(context, "Genesis", justice, featured: [daft]);
        await AddSongAsync(context, "Alone", pharrell, featured: [pharrell]);

        var songs = SongSeed.Service(context);

        foreach (var filter in new[] { new SongListFilter(), new SongListFilter { HasFile = false }, new SongListFilter { Term = "e" } })
        {
            var cards = (await PostersAsync(context, filter)).Records;

            cards.Should().NotBeEmpty();

            foreach (var card in cards)
            {
                var shown = await songs.GetPageAsync(
                    new PagingSpec(1, 100, "title", descending: false),
                    filter with { ArtistId = card.Id },
                    CancellationToken.None);
                var shownMissing = await songs.GetPageAsync(
                    new PagingSpec(1, 100, "title", descending: false),
                    filter with { ArtistId = card.Id, HasFile = false },
                    CancellationToken.None);

                card.SongCount.Should().Be(shown.TotalRecords, $"{card.Name} with {filter}");
                card.MissingCount.Should().Be(shownMissing.TotalRecords, $"{card.Name} with {filter}");
            }
        }

        var all = (await PostersAsync(context, new SongListFilter())).Records;

        // Pharrell is the primary artist of two songs and credited on four: the card says four.
        all.Single(card => card.Name == "Pharrell Williams").SongCount.Should().Be(4);
        all.Single(card => card.Name == "Daft Punk").SongCount.Should().Be(3);
        all.Single(card => card.Name == "Daft Punk").MissingCount.Should().Be(2);
        all.Single(card => card.Name == "Justice").SongCount.Should().Be(1);
    }

    [Fact]
    public async Task With_the_artist_filter_set_the_cards_are_chosen_by_it_but_counted_without_it()
    {
        await using var context = await ContextAsync();
        var daft = Artist("Daft Punk", "Daft Punk");
        var pharrell = Artist("Pharrell Williams", "Williams, Pharrell");

        await AddSongAsync(context, "Get Lucky", daft, featured: [pharrell]);
        await AddSongAsync(context, "Instant Crush", daft);
        await AddSongAsync(context, "Happy", pharrell);
        await AddSongAsync(context, "Gust", pharrell);

        // Clicking a card replaces the artist filter, so the counts must not be taken with it applied.
        var cards = (await PostersAsync(context, new SongListFilter { ArtistId = daft.Id })).Records;
        var songs = SongSeed.Service(context);

        cards.Select(card => card.Name).Should().Equal("Daft Punk");

        var cardCount = cards.Single().SongCount;
        var listed = await songs.GetPageAsync(
            new PagingSpec(1, 100, "title", descending: false),
            new SongListFilter { ArtistId = daft.Id },
            CancellationToken.None);

        cardCount.Should().Be(listed.TotalRecords);

        // Filtered to Pharrell: Daft Punk gets a card because of the one song Pharrell is on, but its count is every
        // matching song it is credited on, which is what the list shows once the card replaces the filter.
        var withFeatured = (await PostersAsync(context, new SongListFilter { ArtistId = pharrell.Id })).Records;

        withFeatured.Select(card => card.Name).Should().Equal("Daft Punk", "Pharrell Williams");
        withFeatured.Single(card => card.Name == "Daft Punk").SongCount.Should().Be(2, "all of Daft Punk's songs, not only the one Pharrell is on");
        withFeatured.Single(card => card.Name == "Pharrell Williams").SongCount.Should().Be(3);
    }

    [Fact]
    public async Task A_song_credited_twice_to_one_artist_counts_once()
    {
        await using var context = await ContextAsync();
        var artist = Artist("Solo", "Solo");

        await AddSongAsync(context, "Alone", artist, featured: [artist]);

        var card = (await PostersAsync(context, new SongListFilter())).Records.Single();

        card.SongCount.Should().Be(1);
        card.MissingCount.Should().Be(1);
    }

    [Fact]
    public async Task Every_song_filter_reaches_the_posters()
    {
        await using var context = await ContextAsync();
        var second = await SongSeed.AddLibraryAsync(context);
        var alpha = Artist("Alpha Artist", "Alpha Artist");
        var bravo = Artist("Bravo Artist", "Bravo Artist");
        var charlie = Artist("Charlie Artist", "Charlie Artist");
        var delta = Artist("Delta Artist", "Delta Artist");
        var echo = Artist("Echo Artist", "Echo Artist");
        var foxtrot = Artist("Foxtrot Artist", "Foxtrot Artist");

        await AddSongAsync(context, "One", alpha, fileQuality: SongSeed.HighQuality, tags: ["chill"]);
        await AddSongAsync(context, "Two", bravo, monitored: false);
        await AddSongAsync(context, "Three", charlie, fileQuality: SongSeed.LowQuality, profileId: SeedData.LosslessProfileId);
        await AddSongAsync(context, "Four", delta, libraryId: second.Id);
        await AddSongAsync(context, "Five", echo, featured: [alpha]);
        await AddSongAsync(context, "Six", foxtrot, fileQuality: SongSeed.LowQuality);

        await AssertNamesAsync(context, new SongListFilter { Monitored = false }, "Bravo Artist");
        await AssertNamesAsync(context, new SongListFilter { HasFile = true }, "Alpha Artist", "Charlie Artist", "Foxtrot Artist");
        await AssertNamesAsync(context, new SongListFilter { LibraryId = second.Id }, "Delta Artist");
        await AssertNamesAsync(context, new SongListFilter { QualityProfileId = SeedData.LosslessProfileId }, "Charlie Artist");
        await AssertNamesAsync(context, new SongListFilter { QualityId = SongSeed.HighQuality }, "Alpha Artist");
        await AssertNamesAsync(context, new SongListFilter { Tag = "chill" }, "Alpha Artist");
        await AssertNamesAsync(context, new SongListFilter { Term = "Five" }, "Echo Artist");
        await AssertNamesAsync(context, new SongListFilter { CutoffMet = true }, "Alpha Artist");
        await AssertNamesAsync(context, new SongListFilter { CutoffMet = false }, "Charlie Artist", "Foxtrot Artist");

        // The artist filter keeps the songs the artist is credited on; the card is the primary artist's.
        await AssertNamesAsync(context, new SongListFilter { ArtistId = alpha.Id }, "Alpha Artist", "Echo Artist");
        await AssertNamesAsync(context, new SongListFilter { Tag = "chill", HasFile = false });
    }

    [Fact]
    public async Task Pages_cover_every_artist_once_and_report_the_total()
    {
        await using var context = await ContextAsync();

        foreach (var name in new[] { "A", "B", "C", "D", "E" })
        {
            await AddSongAsync(context, "Song " + name, Artist("Artist " + name, "Artist " + name));
        }

        var service = new ArtistPosterService(context);
        var names = new List<string>();

        for (var page = 1; page <= 3; page++)
        {
            var result = await service.GetPageAsync(new PagingSpec(page, 2, "name", descending: false), new SongListFilter());

            result.TotalRecords.Should().Be(5);
            names.AddRange(result.Records.Select(card => card.Name));
        }

        names.Should().Equal("Artist A", "Artist B", "Artist C", "Artist D", "Artist E");
    }

    [Fact]
    public async Task Group_by_artist_orders_by_primary_artist_across_pages_then_by_the_sort()
    {
        await using var context = await ContextAsync();
        var zed = Artist("Zed", "Zed");
        var abel = Artist("Abel", "Abel");

        // Titles that sort the other way round from the artists, so grouping visibly changes the order.
        await AddSongAsync(context, "B1", zed);
        await AddSongAsync(context, "Y2", abel);
        await AddSongAsync(context, "B3", zed);
        await AddSongAsync(context, "Y1", abel);
        await AddSongAsync(context, "B2", zed);

        var songs = SongSeed.Service(context);
        var titles = new List<string>();

        for (var page = 1; page <= 3; page++)
        {
            var result = await songs.GetPageAsync(
                new PagingSpec(page, 2, "title", descending: false),
                new SongListFilter { GroupByArtist = true },
                CancellationToken.None);

            titles.AddRange(result.Records.Select(song => song.Title));
        }

        titles.Should().Equal("Y1", "Y2", "B1", "B2", "B3");

        // Without the flag nothing changes: the plain title sort.
        var plain = await songs.GetPageAsync(
            new PagingSpec(1, 10, "title", descending: false),
            new SongListFilter(),
            CancellationToken.None);

        plain.Records.Select(song => song.Title).Should().Equal("B1", "B2", "B3", "Y1", "Y2");
    }

    public void Dispose()
    {
        _database.Dispose();
        GC.SuppressFinalize(this);
    }

    private static Artist Artist(string name, string sortName) => new() { Name = name, SortName = sortName };

    private static async Task AddSongAsync(
        WondarrDbContext context,
        string title,
        Artist primary,
        IReadOnlyList<Artist>? featured = null,
        bool monitored = true,
        long? fileQuality = null,
        long libraryId = SeedData.DefaultLibraryId,
        long profileId = SeedData.StandardProfileId,
        string[]? tags = null)
    {
        var song = new Song
        {
            Title = title,
            ArtistCredit = primary.Name,
            PrimaryArtist = primary,
            Monitored = monitored,
            QualityProfileId = profileId,
            LibraryId = libraryId,
            AddedBy = "test",
            Tags = [.. tags ?? []],
        };

        song.Artists.Add(new SongArtist { Artist = primary, Role = ArtistRole.Main, Position = 1 });

        var position = 2;

        foreach (var guest in featured ?? [])
        {
            song.Artists.Add(new SongArtist { Artist = guest, Role = ArtistRole.Featured, Position = position++ });
        }

        if (fileQuality is { } quality)
        {
            song.File = new SongFile
            {
                Path = $"/music/{Guid.NewGuid():N}.flac",
                Codec = "flac",
                Container = "flac",
                Size = 1,
                QualityId = quality,
                SourceType = "soulseek",
            };
        }

        context.Songs.Add(song);
        await context.SaveChangesAsync();
    }

    private static Task<PagedResult<ArtistPoster>> PostersAsync(WondarrDbContext context, SongListFilter filter) =>
        new ArtistPosterService(context).GetPageAsync(new PagingSpec(1, 100, "name", descending: false), filter);

    private static async Task AssertNamesAsync(WondarrDbContext context, SongListFilter filter, params string[] expected)
    {
        var page = await PostersAsync(context, filter);

        page.Records.Select(card => card.Name).Should().Equal(expected, $"for {filter}");
        page.TotalRecords.Should().Be(expected.Length);
    }

    private async Task<WondarrDbContext> ContextAsync()
    {
        await _database.MigrateAsync(_time);

        return _database.CreateContext(_time);
    }
}

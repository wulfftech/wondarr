using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Wondarr.Core.Albums;
using Wondarr.Core.Domain;
using Wondarr.Core.Identity;
using Wondarr.Core.Jobs;
using Wondarr.Core.Messaging;
using Wondarr.Core.Persistence;
using Wondarr.Core.Requests;
using Wondarr.Core.Songs;
using Wondarr.Core.Tests.Persistence;
using Xunit;
using static Wondarr.Core.Tests.Requests.RequestTestData;

namespace Wondarr.Core.Tests.Requests;

/// <summary>An approved request becoming ordinary wanted songs, and coming back when it cannot.</summary>
public sealed class AddRequestCommandHandlerTests : IDisposable
{
    private static readonly CancellationToken Token = CancellationToken.None;

    private readonly SqliteTestDatabase _database = new();
    private readonly IIdentityResolver _identities = Substitute.For<IIdentityResolver>();
    private readonly ISongService _songs = Substitute.For<ISongService>();
    private readonly IAlbumService _albums = Substitute.For<IAlbumService>();
    private readonly IRequestSettingsService _settings = Substitute.For<IRequestSettingsService>();
    private readonly IEventAggregator _events = Substitute.For<IEventAggregator>();

    public AddRequestCommandHandlerTests() =>
        _settings.GetAsync(Token).ReturnsForAnyArgs(new RequestSettings { QualityProfileId = 3, LibraryId = 4 });

    public void Dispose() => _database.Dispose();

    [Fact]
    public async Task A_song_is_added_with_the_settings_and_its_origin_and_linked()
    {
        await using var context = await OpenAsync();
        var request = await ApprovedAsync(context, MusicRequestKind.Song, Item(0, mbid: Mbid));
        var song = await AddSongAsync(context, "Glasshouse");
        _identities.GetIdentityAsync(Mbid, null, Token).Returns(Identity("Glasshouse"));
        Adds(song);

        await RunAsync(context, request.Id);

        await _songs.Received(1).AddIdentitiesAsync(
            Arg.Is<IReadOnlyList<SongIdentity>>(list => list.Count == 1),
            Arg.Is<SongAddOptions>(options => options.AddedBy == $"request:{request.Id}"
                && options.QualityProfileId == 3
                && options.LibraryId == 4
                && options.Monitored
                && options.SearchOnAdd),
            Arg.Any<CancellationToken>());

        var saved = await ReadAsync(request.Id);
        saved.AddedAt.Should().NotBeNull();
        saved.Message.Should().BeNull();
        saved.Items.Should().ContainSingle().Which.SongId.Should().Be(song.Id);
    }

    [Fact]
    public async Task An_artists_songs_go_through_the_deezer_link_and_what_is_already_held_is_left_alone()
    {
        await using var context = await OpenAsync();
        var held = await AddSongAsync(context, "Held");
        var added = await AddSongAsync(context, "New");
        var request = await ApprovedAsync(context, MusicRequestKind.Artist, Item(0, songId: held.Id), Item(1, deezerId: 7), Item(2, deezerId: 8));
        _identities.ResolveAsync("https://www.deezer.com/track/7", Token)
            .Returns(new ResolveResult { Status = ResolveStatus.Resolved, Identity = Identity("New") });
        _identities.ResolveAsync("https://www.deezer.com/track/8", Token)
            .Returns(new ResolveResult { Status = ResolveStatus.Unresolved });
        Adds(added);

        await RunAsync(context, request.Id);

        var saved = await ReadAsync(request.Id);
        saved.Items.OrderBy(item => item.Position).Select(item => item.SongId).Should().Equal(held.Id, added.Id, null);
        saved.Message.Should().Be("1 song could not be added");
        saved.SongCount.Should().Be(1, "the week counts what was added");
    }

    [Fact]
    public async Task A_song_that_was_here_but_not_wanted_becomes_wanted()
    {
        await using var context = await OpenAsync();
        var request = await ApprovedAsync(context, MusicRequestKind.Song, Item(0, mbid: Mbid));
        var song = await AddSongAsync(context, "Glasshouse", monitored: false);
        _identities.GetIdentityAsync(Mbid, null, Token).Returns(Identity("Glasshouse"));
        Adds(song);

        await RunAsync(context, request.Id);

        await _songs.Received(1).UpdateAsync(song.Id, true, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_album_adds_only_the_saved_tracks_and_links_them_from_the_tracklist()
    {
        await using var context = await OpenAsync();
        var one = await AddSongAsync(context, "One");
        var request = await ApprovedAsync(context, MusicRequestKind.Album, Item(0, mbid: Mbid), Item(1, mbid: OtherMbid, songId: one.Id));
        _albums.GetTracklistAsync(new AlbumRef("musicbrainz", "release"), Token).Returns(
        [
            new AlbumTrack { Disc = 1, Position = 1, Title = "One", ArtistCredit = "A", MbRecordingId = Mbid.ToUpperInvariant(), SongId = one.Id },
        ]);

        await RunAsync(context, request.Id);

        await _albums.Received(1).AddAsync(
            Arg.Is<AlbumAddRequest>(add => add.TrackKeys!.Single() == Mbid
                && add.AddedBy == $"request:{request.Id}"
                && add.LibraryId == 4),
            Arg.Any<Func<string, Task>?>(),
            Arg.Any<CancellationToken>());
        (await ReadAsync(request.Id)).Items.Should().OnlyContain(item => item.SongId == one.Id);
    }

    [Fact]
    public async Task When_nothing_could_be_added_the_request_goes_back_to_the_owner()
    {
        await using var context = await OpenAsync();
        var request = await ApprovedAsync(context, MusicRequestKind.Song, Item(0, mbid: Mbid));
        Adds();

        await RunAsync(context, request.Id);

        var saved = await ReadAsync(request.Id);
        (saved.State, saved.DecidedAt, saved.AddedAt).Should().Be((MusicRequestState.Requested, null, null));
        saved.Message.Should().Be("No song could be added");
        await _events.Received(1).PublishAsync(new MusicRequestSubmittedEvent(request.Id), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_outage_puts_it_back_with_the_reason_and_fails_the_command()
    {
        await using var context = await OpenAsync();
        var request = await ApprovedAsync(context, MusicRequestKind.Song, Item(0, mbid: Mbid));
        _identities.GetIdentityAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromException<SongIdentity?>(new HttpRequestException("no answer")));

        var act = () => RunAsync(context, request.Id);

        await act.Should().ThrowAsync<HttpRequestException>();
        var saved = await ReadAsync(request.Id);
        (saved.State, saved.Message).Should().Be((MusicRequestState.Requested, "no answer"));
    }

    [Fact]
    public async Task A_provider_that_does_not_answer_in_time_puts_it_back_as_well()
    {
        await using var context = await OpenAsync();
        var request = await ApprovedAsync(context, MusicRequestKind.Song, Item(0, mbid: Mbid));
        _identities.GetIdentityAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromException<SongIdentity?>(new TaskCanceledException("musicbrainz did not answer")));

        var act = () => RunAsync(context, request.Id);

        await act.Should().ThrowAsync<TaskCanceledException>();
        var saved = await ReadAsync(request.Id);
        (saved.State, saved.DecidedAt, saved.Message)
            .Should().Be((MusicRequestState.Requested, null, "A music service did not answer in time"));
    }

    [Fact]
    public async Task A_failure_after_the_songs_were_added_puts_it_back_with_nothing_linked()
    {
        await using var context = await OpenAsync();
        var request = await ApprovedAsync(context, MusicRequestKind.Song, Item(0, mbid: Mbid));
        var song = await AddSongAsync(context, "Glasshouse", monitored: false);
        _identities.GetIdentityAsync(Mbid, null, Token).ReturnsForAnyArgs(Identity("Glasshouse"));
        Adds(song);
        _songs.UpdateAsync(default, default, default, default)
            .ReturnsForAnyArgs(Task.FromException<Song?>(new InvalidOperationException("the database is locked")));

        var act = () => RunAsync(context, request.Id);

        await act.Should().ThrowAsync<InvalidOperationException>();
        var saved = await ReadAsync(request.Id);
        (saved.State, saved.AddedAt, saved.Message).Should().Be((MusicRequestState.Requested, null, "the database is locked"));
        saved.Items.Should().OnlyContain(item => item.SongId == null);
    }

    [Fact]
    public async Task Wondarr_stopping_leaves_it_approved_for_the_next_start()
    {
        await using var context = await OpenAsync();
        var request = await ApprovedAsync(context, MusicRequestKind.Song, Item(0, mbid: Mbid));
        using var stopping = new CancellationTokenSource();
        _identities.GetIdentityAsync(default, default, default).ReturnsForAnyArgs(_ =>
        {
            stopping.Cancel();

            return Task.FromCanceled<SongIdentity?>(stopping.Token);
        });

        var act = () => RunAsync(context, request.Id, stopping.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await ReadAsync(request.Id)).State.Should().Be(MusicRequestState.Approved);
    }

    [Theory]
    [InlineData(MusicRequestState.Requested)]
    [InlineData(MusicRequestState.Declined)]
    public async Task A_request_that_is_not_approved_adds_nothing(MusicRequestState state)
    {
        await using var context = await OpenAsync();
        var request = await ApprovedAsync(context, MusicRequestKind.Song, Item(0, mbid: Mbid));
        await context.MusicRequests.ExecuteUpdateAsync(set => set.SetProperty(row => row.State, state));

        await RunAsync(context, request.Id);

        await _songs.DidNotReceiveWithAnyArgs().AddIdentitiesAsync(default!, default!, default);
    }

    [Fact]
    public async Task An_approved_request_with_no_add_behind_it_is_queued_at_the_start_and_again_later()
    {
        await using var context = await OpenAsync();
        var first = await ApprovedAsync(context, MusicRequestKind.Song, Item(0, mbid: Mbid));
        var done = await ApprovedAsync(context, MusicRequestKind.Song, Item(0, mbid: Mbid));
        await context.MusicRequests.Where(row => row.Id == done.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.AddedAt, (DateTime?)DateTime.UnixEpoch));
        var queued = new ConcurrentQueue<string>();
        var commands = Substitute.For<ICommandQueue>();
        commands.EnqueueAsync(default!, default, default, default).ReturnsForAnyArgs(call =>
        {
            queued.Enqueue(call.ArgAt<string>(1));

            return new CommandRecord();
        });
        await using var services = new ServiceCollection()
            .AddScoped(_ => _database.CreateContext(TimeProvider.System))
            .AddSingleton(commands)
            .BuildServiceProvider();
        var time = new FakeTimeProvider();
        using var sweep = new RequestSweepService(
            services.GetRequiredService<IServiceScopeFactory>(), time, NullLogger<RequestSweepService>.Instance);

        await sweep.StartAsync(Token);
        await WaitForAsync(() => queued.Count == 1);
        queued.Should().OnlyContain(body => body.Contains($"\"requestId\":{first.Id}}}", StringComparison.Ordinal));

        // Stuck while Wondarr runs: a crash between storing the approval and queueing the add.
        var stuck = await ApprovedAsync(context, MusicRequestKind.Song, Item(0, mbid: Mbid));
        await WaitForAsync(() =>
        {
            time.Advance(RequestSweepService.Interval);

            return queued.Any(body => body.Contains($"\"requestId\":{stuck.Id}}}", StringComparison.Ordinal));
        });
        await sweep.StopAsync(Token);
    }

    private static async Task WaitForAsync(Func<bool> done)
    {
        for (var attempt = 0; attempt < 200 && !done(); attempt++)
        {
            await Task.Delay(50);
        }

        done().Should().BeTrue("it should happen within ten seconds");
    }

    private void Adds(params Song[] songs) =>
        _songs.AddIdentitiesAsync(default!, default!, default).ReturnsForAnyArgs(call =>
            call.ArgAt<IReadOnlyList<SongIdentity>>(0)
                .Zip(songs, (identity, song) => new SongAddResult(identity, SongAddOutcome.Added, song))
                .ToList());

    private Task<string?> RunAsync(WondarrDbContext context, long requestId, CancellationToken token = default) =>
        new AddRequestCommandHandler(
            context, _identities, _songs, _albums, _settings, _events, new RequestNotifier(_events, TimeProvider.System), TimeProvider.System)
            .ExecuteAsync(
                new CommandContext(1, $$"""{"name":"AddRequest","requestId":{{requestId}}}""", CommandTrigger.Manual, _ => Task.CompletedTask),
                token);

    private async Task<MusicRequest> ReadAsync(long id)
    {
        await using var context = _database.CreateContext(TimeProvider.System);

        return await context.MusicRequests.Include(row => row.Items).SingleAsync(row => row.Id == id);
    }

    private static async Task<MusicRequest> ApprovedAsync(
        WondarrDbContext context,
        MusicRequestKind kind,
        params MusicRequestItem[] items)
    {
        var requester = await context.Requesters.FirstOrDefaultAsync() ?? await AddRequesterAsync(context);
        var request = new MusicRequest
        {
            RequesterId = requester.Id,
            Kind = kind,
            Source = "musicbrainz",
            SourceId = "id",
            ReleaseId = kind == MusicRequestKind.Album ? "release" : null,
            Title = "Glasshouse",
            SongCount = 1,
            State = MusicRequestState.Approved,
            DecidedAt = DateTime.UnixEpoch,
            Items = [.. items],
        };
        context.MusicRequests.Add(request);
        await context.SaveChangesAsync();

        return request;
    }

    private static MusicRequestItem Item(int position, string? mbid = null, long? deezerId = null, long? songId = null) =>
        new() { Position = position, Title = "Item " + position, MbRecordingId = mbid, DeezerId = deezerId, SongId = songId };

    private static SongIdentity Identity(string title) =>
        new() { Source = "musicbrainz", MbRecordingId = Mbid, Title = title, ArtistCredit = "The Tin Meridians" };

    private async Task<WondarrDbContext> OpenAsync()
    {
        await _database.MigrateAsync(TimeProvider.System);

        return _database.CreateContext(TimeProvider.System);
    }
}

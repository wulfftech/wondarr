using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Wondarr.Core.Domain;
using Wondarr.Core.Jobs;
using Wondarr.Core.Messaging;
using Wondarr.Core.Paging;
using Wondarr.Core.Persistence;
using Wondarr.Core.Requests;
using Wondarr.Core.Tests.Persistence;
using Xunit;
using static Wondarr.Core.Tests.Requests.RequestTestData;

namespace Wondarr.Core.Tests.Requests;

/// <summary>Making, counting, settling and reading requests over a real database.</summary>
public sealed class MusicRequestServiceTests : IDisposable
{
    private static readonly CancellationToken Token = CancellationToken.None;

    private readonly SqliteTestDatabase _database = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
    private readonly IRequestTargetResolver _targets = Substitute.For<IRequestTargetResolver>();
    private readonly ICommandQueue _commands = Commands();
    private readonly IEventAggregator _events = Substitute.For<IEventAggregator>();
    private readonly RequestGate _gate = new();

    public void Dispose()
    {
        _gate.Dispose();
        _database.Dispose();
    }

    [Fact]
    public async Task A_request_waits_for_the_owner_and_adds_nothing()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context);
        Resolve(Song(1));

        var outcome = await Service(context).CreateAsync(requester.Id, MusicRequestKind.Song, "musicbrainz", Mbid, Token);

        var accepted = outcome.Should().BeOfType<RequestOutcome.Accepted>().Subject;
        accepted.IsNew.Should().BeTrue();
        accepted.View.Status.Should().Be(RequestStatus.Requested);
        (await Service(context).CountPendingAsync(Token)).Should().Be(1);
        await NothingQueuedAsync();
        await _events.Received(1).PublishAsync(Arg.Any<MusicRequestSubmittedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_request_of_somebody_on_auto_is_approved_and_queued_and_notifies_nobody()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context, approval: RequestApproval.Auto);
        Resolve(Song(1));

        var outcome = await Service(context).CreateAsync(requester.Id, MusicRequestKind.Song, "deezer", "42", Token);

        outcome.Should().BeOfType<RequestOutcome.Accepted>().Which.View.Status.Should().Be(RequestStatus.Approved);
        await QueuedAsync(1);
        await _events.DidNotReceive().PublishAsync(Arg.Any<MusicRequestSubmittedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_album_counts_the_songs_it_adds_and_not_the_ones_the_library_holds()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context, limit: 3);
        var held = await AddSongAsync(context, "Held", withFile: true);
        Resolve(Song(1), Song(2), Song(3, held.Id, hasFile: true));

        var outcome = await Service(context).CreateAsync(requester.Id, MusicRequestKind.Album, "musicbrainz", Mbid, Token);

        outcome.Should().BeOfType<RequestOutcome.Accepted>().Which.View.Request.SongCount.Should().Be(2);
        (await Service(context).GetAllowanceAsync(requester.Id, Token)).Left.Should().Be(1);
    }

    [Fact]
    public async Task A_request_that_does_not_fit_the_week_is_refused_with_both_numbers_and_stored_nowhere()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context, limit: 2);
        Resolve(Song(1), Song(2), Song(3));

        var outcome = await Service(context).CreateAsync(requester.Id, MusicRequestKind.Album, "musicbrainz", Mbid, Token);

        outcome.Should().Be(new RequestOutcome.OverLimit(3, 2));
        (await context.MusicRequests.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Requests_made_at_the_same_moment_cannot_pass_the_limit_together()
    {
        await using var setup = await OpenAsync();
        var requester = await AddRequesterAsync(setup, limit: 3);
        Resolve(Song(1));

        var outcomes = await Task.WhenAll(Enumerable.Range(1, 8).Select(async number =>
        {
            await using var context = _database.CreateContext(_time);

            return await Service(context).CreateAsync(
                requester.Id, MusicRequestKind.Song, "deezer", number.ToString(System.Globalization.CultureInfo.InvariantCulture), Token);
        }));

        outcomes.OfType<RequestOutcome.Accepted>().Should().HaveCount(3);
        outcomes.OfType<RequestOutcome.OverLimit>().Should().HaveCount(5);
    }

    [Fact]
    public async Task Zero_is_no_limit()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context, limit: 0);
        Resolve([.. Enumerable.Range(1, 60).Select(number => Song(number))]);

        var outcome = await Service(context).CreateAsync(requester.Id, MusicRequestKind.Album, "musicbrainz", Mbid, Token);

        outcome.Should().BeOfType<RequestOutcome.Accepted>();
        (await Service(context).GetAllowanceAsync(requester.Id, Token)).Left.Should().BeNull();
    }

    [Fact]
    public async Task A_week_later_or_once_declined_or_cancelled_a_request_no_longer_counts()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context, limit: 3);
        Resolve(Song(1));
        var service = Service(context);
        var first = await MakeAsync(service, requester.Id, "1");
        var second = await MakeAsync(service, requester.Id, "2");
        await MakeAsync(service, requester.Id, "3");
        (await service.GetAllowanceAsync(requester.Id, Token)).Left.Should().Be(0);

        await service.SettleAsync(first, approve: false, Token);
        (await service.GetAllowanceAsync(requester.Id, Token)).Left.Should().Be(1);

        (await service.CancelAsync(requester.Id, second, Token)).Should().BeTrue();
        (await service.GetAllowanceAsync(requester.Id, Token)).Left.Should().Be(2);

        _time.Advance(TimeSpan.FromDays(7));
        (await service.GetAllowanceAsync(requester.Id, Token)).Left.Should().Be(3);
    }

    [Fact]
    public async Task Asking_twice_gives_the_same_request_and_a_declined_one_can_be_asked_again()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context);
        Resolve(Song(1));
        var service = Service(context);
        var id = await MakeAsync(service, requester.Id, "1");

        var again = await service.CreateAsync(requester.Id, MusicRequestKind.Song, "deezer", "1", Token);
        again.Should().BeOfType<RequestOutcome.Accepted>().Which.IsNew.Should().BeFalse();

        await service.SettleAsync(id, approve: false, Token);
        var afterDecline = await service.CreateAsync(requester.Id, MusicRequestKind.Song, "deezer", "1", Token);
        afterDecline.Should().BeOfType<RequestOutcome.Accepted>().Which.IsNew.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, RequestStatus.Available)]
    [InlineData(false, RequestStatus.Searching)]
    public async Task Something_the_library_already_has_or_wants_is_not_a_request(bool hasFile, RequestStatus expected)
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context);
        var song = await AddSongAsync(context, "Held", withFile: hasFile);
        Resolve(Song(1, song.Id, hasFile));

        var outcome = await Service(context).CreateAsync(requester.Id, MusicRequestKind.Song, "deezer", "1", Token);

        outcome.Should().Be(new RequestOutcome.AlreadyHeld(expected));
        (await context.MusicRequests.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(MusicRequestKind.Song, "musicbrainz", "not-an-id")]
    [InlineData(MusicRequestKind.Song, "deezer", "-4")]
    [InlineData(MusicRequestKind.Song, "deezer", "../4")]
    [InlineData(MusicRequestKind.Song, "beatport", "4")]
    [InlineData(MusicRequestKind.Artist, "musicbrainz", Mbid)]
    public async Task An_id_that_cannot_be_one_is_refused_before_any_lookup(MusicRequestKind kind, string source, string id)
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context);

        var act = () => Service(context).CreateAsync(requester.Id, kind, source, id, Token);

        await act.Should().ThrowAsync<ArgumentException>();
        await _targets.DidNotReceiveWithAnyArgs().ResolveAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task Nobody_can_see_or_cancel_another_requesters_request()
    {
        await using var context = await OpenAsync();
        var first = await AddRequesterAsync(context);
        var second = await AddRequesterAsync(context, "1002");
        Resolve(Song(1));
        var service = Service(context);
        var id = await MakeAsync(service, first.Id, "1");

        (await service.CancelAsync(second.Id, id, Token)).Should().BeFalse();
        (await service.ListForAsync(second.Id, Token)).Should().BeEmpty();
        (await service.ListForAsync(first.Id, Token)).Should().ContainSingle();
        (await service.GetStatusesAsync(second.Id, [new RequestLookup(MusicRequestKind.Song, "deezer", "1")], Token))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task Approving_settles_every_waiting_request_for_the_same_thing_once()
    {
        await using var context = await OpenAsync();
        var first = await AddRequesterAsync(context);
        var second = await AddRequesterAsync(context, "1002");
        Resolve(Song(1));
        var service = Service(context);
        var id = await MakeAsync(service, first.Id, "1");
        await MakeAsync(service, second.Id, "1");
        await MakeAsync(service, second.Id, "2");

        (await service.SettleAsync(id, approve: true, Token)).Should().BeTrue();
        (await service.SettleAsync(id, approve: true, Token)).Should().BeFalse("it does not wait any more");

        await QueuedAsync(2);
        (await service.CountPendingAsync(Token)).Should().Be(1);
        (await service.CancelAsync(first.Id, id, Token)).Should().BeFalse("only a waiting request can be taken back");
    }

    [Fact]
    public async Task The_status_follows_the_songs()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context);
        Resolve(Song(1), Song(2));
        var service = Service(context);
        var id = (await service.CreateAsync(requester.Id, MusicRequestKind.Album, "deezer", "9", Token))
            .Should().BeOfType<RequestOutcome.Accepted>().Subject.View.Request.Id;

        await service.SettleAsync(id, approve: true, Token);
        (await OnlyAsync(service, requester.Id)).Status.Should().Be(RequestStatus.Approved);

        // What the add does: links the songs and stamps the request.
        var one = await AddSongAsync(context, "Song 1");
        var two = await AddSongAsync(context, "Song 2", withFile: true);
        var items = await context.MusicRequestItems.OrderBy(item => item.Position).ToListAsync();
        items[0].SongId = one.Id;
        items[1].SongId = two.Id;
        await context.SaveChangesAsync();
        await context.MusicRequests.ExecuteUpdateAsync(set => set.SetProperty(row => row.AddedAt, (DateTime?)DateTime.UnixEpoch));

        var searching = await OnlyAsync(service, requester.Id);
        (searching.Status, searching.Have, searching.Total).Should().Be((RequestStatus.Searching, 1, 2));

        one.File = File("Song 1");
        await context.SaveChangesAsync();
        (await OnlyAsync(service, requester.Id)).Status.Should().Be(RequestStatus.Available);

        context.Songs.RemoveRange(one, two);
        await context.SaveChangesAsync();
        (await service.ListForAsync(requester.Id, Token)).Should().BeEmpty();
        var history = await service.GetPageAsync(new PagingSpec(1, 20, null, true), pending: false, Token);
        history.Records.Should().ContainSingle().Which.Status.Should().Be(RequestStatus.Removed);
    }

    [Fact]
    public async Task Search_results_show_what_the_library_has_and_what_was_asked_for()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context);
        await AddSongAsync(context, "Held", mbid: Mbid, withFile: true);
        await AddSongAsync(context, "Wanted", deezerId: 77);
        await AddSongAsync(context, "Not wanted", deezerId: 78, monitored: false);
        Resolve(Song(1));
        var service = Service(context);
        await service.CreateAsync(requester.Id, MusicRequestKind.Artist, "deezer", "5", Token);

        var held = new RequestLookup(MusicRequestKind.Song, "musicbrainz", Mbid);
        var wanted = new RequestLookup(MusicRequestKind.Song, "musicbrainz", OtherMbid, DeezerId: 77);
        var unwanted = new RequestLookup(MusicRequestKind.Song, "deezer", "78");
        var artist = new RequestLookup(MusicRequestKind.Artist, "deezer", "5");
        var song = new RequestLookup(MusicRequestKind.Song, "deezer", "5");

        var statuses = await service.GetStatusesAsync(requester.Id, [held, wanted, unwanted, artist, song], Token);

        statuses.Should().BeEquivalentTo(new Dictionary<RequestLookup, RequestStatus>
        {
            [held] = RequestStatus.Available,
            [wanted] = RequestStatus.Searching,
            [artist] = RequestStatus.Requested,
        });
    }

    private static async Task<RequestView> OnlyAsync(MusicRequestService service, long requesterId) =>
        (await service.ListForAsync(requesterId, Token)).Should().ContainSingle().Subject;

    private static async Task<long> MakeAsync(MusicRequestService service, long requesterId, string id) =>
        (await service.CreateAsync(requesterId, MusicRequestKind.Song, "deezer", id, Token))
            .Should().BeOfType<RequestOutcome.Accepted>().Subject.View.Request.Id;

    private void Resolve(params RequestTargetSong[] songs) =>
        _targets.ResolveAsync(default, default!, default!, default).ReturnsForAnyArgs(Target("Glasshouse", songs));

    private Task<CommandRecord> QueuedAsync(int times) => _commands.Received(times).EnqueueAsync(
        AddRequestCommandHandler.CommandName, Arg.Any<string?>(), Arg.Any<CommandTrigger>(), Arg.Any<CancellationToken>());

    private Task<CommandRecord> NothingQueuedAsync() => QueuedAsync(0);

    private MusicRequestService Service(WondarrDbContext context) =>
        new(context, _targets, _commands, _events, _gate, _time);

    private async Task<WondarrDbContext> OpenAsync()
    {
        await _database.MigrateAsync(_time);

        return _database.CreateContext(_time);
    }
}

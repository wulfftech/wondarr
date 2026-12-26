using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
    private readonly RequestNotifier _notifier;

    public MusicRequestServiceTests() => _notifier = new RequestNotifier(_events, _time);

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

    [Fact]
    public async Task Approving_queues_the_add_even_when_the_browser_has_gone()
    {
        await using var context = await OpenAsync();
        var first = await AddRequesterAsync(context);
        var second = await AddRequesterAsync(context, "1002");
        Resolve(Song(1));
        var id = await MakeAsync(Service(context), first.Id, "1");
        await MakeAsync(Service(context), second.Id, "1");

        // The tab closes the moment the first request is stored as approved.
        using var browser = new CancellationTokenSource();
        await using var watched = _database.CreateContext(_time, new CancelAfterApproval(browser));
        await Service(watched).SettleAsync(id, approve: true, browser.Token);

        browser.IsCancellationRequested.Should().BeTrue();
        await _commands.Received(2).EnqueueAsync(
            AddRequestCommandHandler.CommandName,
            Arg.Any<string?>(),
            Arg.Any<CommandTrigger>(),
            Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
        (await Service(context).CountPendingAsync(Token)).Should().Be(0);
    }

    [Fact]
    public async Task An_automatic_approval_queues_its_add_with_a_token_nobody_can_cancel()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context, approval: RequestApproval.Auto);
        Resolve(Song(1));
        using var browser = new CancellationTokenSource();

        await Service(context).CreateAsync(requester.Id, MusicRequestKind.Song, "deezer", "42", browser.Token);

        await _commands.Received(1).EnqueueAsync(
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CommandTrigger>(), Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
    }

    [Fact]
    public async Task A_request_whose_add_cannot_be_queued_waits_for_the_owner_again()
    {
        await using var context = await OpenAsync();
        var asks = await AddRequesterAsync(context);
        var auto = await AddRequesterAsync(context, "1002", approval: RequestApproval.Auto);
        Resolve(Song(1));
        var service = Service(context);
        var id = await MakeAsync(service, asks.Id, "1");
        _commands.EnqueueAsync(default!, default, default, default)
            .ReturnsForAnyArgs(Task.FromException<CommandRecord>(new InvalidOperationException("the queue is broken")));

        var approve = () => service.SettleAsync(id, approve: true, Token);
        await approve.Should().ThrowAsync<InvalidOperationException>();

        var outcome = await service.CreateAsync(auto.Id, MusicRequestKind.Song, "deezer", "2", Token);
        outcome.Should().BeOfType<RequestOutcome.Accepted>().Which.View.Status.Should().Be(RequestStatus.Requested);

        var waiting = await service.GetPageAsync(new PagingSpec(1, 20, null, true), pending: true, Token);
        waiting.Records.Should().HaveCount(2);
        waiting.Records.Should().OnlyContain(view => view.Request.Message == "The add could not be queued"
            && view.Request.DecidedAt == null);
    }

    [Fact]
    public async Task Access_turned_off_during_the_lookup_stops_the_request()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context, approval: RequestApproval.Auto);
        _targets.ResolveAsync(default, default!, default!, default).ReturnsForAnyArgs(async Task<RequestTarget?> (_) =>
        {
            await using var owner = _database.CreateContext(_time);
            await owner.Requesters.ExecuteUpdateAsync(set => set.SetProperty(row => row.Enabled, false));

            return Target("Glasshouse", Song(1));
        });

        var outcome = await Service(context).CreateAsync(requester.Id, MusicRequestKind.Song, "deezer", "42", Token);

        outcome.Should().Be(new RequestOutcome.Refused());
        (await context.MusicRequests.CountAsync()).Should().Be(0);
        await NothingQueuedAsync();
    }

    [Fact]
    public async Task Songs_that_could_not_be_added_keep_a_request_from_reading_available_and_can_be_asked_for_again()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context);
        Resolve(Song(1), Song(2), Song(3));
        var service = Service(context);
        var lookup = new RequestLookup(MusicRequestKind.Artist, "deezer", "9");
        var id = (await service.CreateAsync(requester.Id, lookup.Kind, lookup.Source, lookup.Id, Token))
            .Should().BeOfType<RequestOutcome.Accepted>().Subject.View.Request.Id;
        await service.SettleAsync(id, approve: true, Token);

        // The add linked one song with a file and one without; the third failed.
        var one = await AddSongAsync(context, "Song 1", withFile: true);
        var two = await AddSongAsync(context, "Song 2");
        var items = await context.MusicRequestItems.OrderBy(item => item.Position).ToListAsync();
        (items[0].SongId, items[1].SongId) = (one.Id, two.Id);
        await context.SaveChangesAsync();
        await context.MusicRequests.ExecuteUpdateAsync(set => set
            .SetProperty(row => row.AddedAt, (DateTime?)DateTime.UnixEpoch)
            .SetProperty(row => row.SongCount, 2));

        var searching = await OnlyAsync(service, requester.Id);
        (searching.Status, searching.Have, searching.Total).Should().Be((RequestStatus.Searching, 1, 3));

        two.File = File("Song 2");
        await context.SaveChangesAsync();
        var partial = await OnlyAsync(service, requester.Id);
        (partial.Status, partial.Have, partial.Total).Should().Be((RequestStatus.Partial, 2, 3));

        (await service.GetStatusesAsync(requester.Id, [lookup], Token)).Should().BeEmpty("the search offers it again");
        Resolve(Song(1, one.Id, hasFile: true), Song(2, two.Id, hasFile: true), Song(3));
        var again = await service.CreateAsync(requester.Id, lookup.Kind, lookup.Source, lookup.Id, Token);

        again.Should().BeOfType<RequestOutcome.Accepted>().Which.IsNew.Should().BeTrue();
        (await OnlyAsync(service, requester.Id)).Status.Should().Be(RequestStatus.Requested, "the newer request takes its place");
        (await service.GetAllowanceAsync(requester.Id, Token)).Used.Should().Be(3, "each song counts once");
    }

    [Fact]
    public async Task Asking_and_cancelling_in_a_loop_stops_notifying_the_owner()
    {
        await using var context = await OpenAsync();
        var requester = await AddRequesterAsync(context);
        var other = await AddRequesterAsync(context, "1002");
        Resolve(Song(1));
        var service = Service(context);

        for (var turn = 1; turn <= 12; turn++)
        {
            var id = await MakeAsync(service, requester.Id, turn.ToString(System.Globalization.CultureInfo.InvariantCulture));
            (await service.CancelAsync(requester.Id, id, Token)).Should().BeTrue();
        }

        await NotifiedAsync(RequestNotifier.PerWindow);

        await MakeAsync(service, other.Id, "1");
        await NotifiedAsync(RequestNotifier.PerWindow + 1);

        _time.Advance(RequestNotifier.Window);
        await MakeAsync(service, requester.Id, "99");
        await NotifiedAsync(RequestNotifier.PerWindow + 2);
    }

    [Fact]
    public async Task An_approval_and_a_cancel_at_the_same_moment_cannot_both_win()
    {
        await using var setup = await OpenAsync();
        var requester = await AddRequesterAsync(setup, limit: 0);
        Resolve(Song(1));

        for (var round = 1; round <= 15; round++)
        {
            _commands.ClearReceivedCalls();
            var id = await MakeAsync(Service(setup), requester.Id, round.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await using var owner = _database.CreateContext(_time);
            await using var asker = _database.CreateContext(_time);
            using var start = new Barrier(2);

            var approve = Task.Run(async () =>
            {
                start.SignalAndWait();
                return await Service(owner).SettleAsync(id, approve: true, Token);
            });
            var cancel = Task.Run(async () =>
            {
                start.SignalAndWait();
                return await Service(asker).CancelAsync(requester.Id, id, Token);
            });
            var won = await Task.WhenAll(approve, cancel);

            won.Count(result => result).Should().Be(1);
            (await setup.MusicRequests.AnyAsync(row => row.Id == id)).Should().Be(won[0]);
            await QueuedAsync(won[0] ? 1 : 0);
        }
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

    private Task NotifiedAsync(int times) =>
        _events.Received(times).PublishAsync(Arg.Any<MusicRequestSubmittedEvent>(), Arg.Any<CancellationToken>());

    /// <summary>Cancels a token as soon as an update has been written, as a browser that closes just then does.</summary>
    private sealed class CancelAfterApproval(CancellationTokenSource browser) : DbCommandInterceptor
    {
        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            await browser.CancelAsync();

            return result;
        }
    }

    private Task<CommandRecord> QueuedAsync(int times) => _commands.Received(times).EnqueueAsync(
        AddRequestCommandHandler.CommandName, Arg.Any<string?>(), Arg.Any<CommandTrigger>(), Arg.Any<CancellationToken>());

    private Task<CommandRecord> NothingQueuedAsync() => QueuedAsync(0);

    private MusicRequestService Service(WondarrDbContext context) =>
        new(context, _targets, _commands, _events, _notifier, _gate, _time);

    private async Task<WondarrDbContext> OpenAsync()
    {
        await _database.MigrateAsync(_time);

        return _database.CreateContext(_time);
    }
}

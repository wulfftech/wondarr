using System.Collections.Concurrent;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Wondarr.Core.Domain;
using Wondarr.Core.Logging;
using Wondarr.Core.Sources;
using Wondarr.Sources.Torznab.Indexers;
using Xunit;

namespace Wondarr.Sources.Tests.Torznab.Indexers;

/// <summary>
/// A Prowlarr row searches each indexer behind Prowlarr on its own (M-81): the list it reads, the
/// per-indexer limit and cool-down, the fall-back to one request, all against the recorded indexer list.
/// </summary>
public sealed class ProwlarrFanOutTests
{
    private const string Key = "prowlarr-secret-key";
    private static readonly ReleaseQuery Query = new("Daft Punk", "Discovery", 2001);

    [Fact]
    public void The_indexer_list_filter_keeps_the_enabled_indexers_of_the_row_s_protocol_that_fit_its_categories()
    {
        var list = ProwlarrUpstreams.ParseList(TorznabFixtures.Read("prowlarr-indexers.json"))!;

        ProwlarrUpstreams.Fit(list, DownloadProtocol.Torrent, [3000]).Select(info => info.Id).Should().Equal(27, 53, 5, 62);
        ProwlarrUpstreams.Fit(list, DownloadProtocol.Torrent, [3040]).Select(info => info.Id).Should().Equal(27, 53, 5, 62);
        ProwlarrUpstreams.Fit(list, DownloadProtocol.Usenet, [3000]).Select(info => info.Id).Should().Equal(61);
        ProwlarrUpstreams.Fit(list, DownloadProtocol.Torrent, [5000]).Select(info => info.Id).Should().Equal(27, 29, 53, 5, 62);
    }

    [Fact]
    public async Task Each_fitting_indexer_is_searched_in_its_own_request_with_the_key_only_in_the_header()
    {
        var rig = new Rig();

        var releases = await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);

        var searches = rig.Handler.Searches;
        searches.Select(request => request.UpstreamId).Should().BeEquivalentTo([27, 53, 5, 62]);
        searches.Should().OnlyContain(request => request.Uri.AbsolutePath == "/api/v1/search");
        searches.Should().OnlyContain(request => request.Uri.Query.Split('&').Count(part => part.StartsWith("indexerIds=", StringComparison.Ordinal)) == 1);
        searches.Should().OnlyContain(request => request.Uri.Query.Contains("categories=3000", StringComparison.Ordinal) && request.Uri.Query.Contains("query=Daft%20Punk%20Discovery", StringComparison.Ordinal));
        rig.Handler.Requests.Should().OnlyContain(request => request.Key == Key && !request.Uri.ToString().Contains(Key, StringComparison.Ordinal));
        releases.Select(release => release.ReleaseId).Should().Equal("g-27", "g-53", "g-5", "g-62");
    }

    [Fact]
    public async Task A_slow_upstream_loses_only_its_own_results()
    {
        var rig = new Rig();
        rig.Handler.Modes[53] = Mode.Hang;

        var search = rig.Client.SearchAsync(Row(), Query, CancellationToken.None);
        await rig.Handler.WaitForAsync(() => rig.Handler.Searches.Any(request => request.UpstreamId == 53) && rig.Handler.Completed == 3);
        search.IsCompleted.Should().BeFalse("the slow upstream is still within its limit");
        rig.Time.Advance(TimeSpan.FromSeconds(20));
        var releases = await search;

        releases.Select(release => release.ReleaseId).Should().Equal("g-27", "g-5", "g-62");
        var warning = rig.Logger.Lines.Should().ContainSingle(line => line.Contains("RuTracker.org", StringComparison.Ordinal)).Subject;
        warning.Should().Contain("did not answer within 20 s").And.Contain("10 minutes").And.Contain("Prowlarr (MediaServer)");
        rig.Logger.Lines.Should().NotContain(line => line.Contains(Key, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_upstream_is_left_out_for_ten_minutes_and_asked_again_after_that()
    {
        var rig = new Rig();
        rig.Handler.Modes[53] = Mode.Hang;
        var first = rig.Client.SearchAsync(Row(), Query, CancellationToken.None);
        await rig.Handler.WaitForAsync(() => rig.Handler.Searches.Any(request => request.UpstreamId == 53) && rig.Handler.Completed == 3);
        rig.Time.Advance(TimeSpan.FromSeconds(20));
        await first;
        rig.Handler.Modes[53] = Mode.Ok;

        rig.Time.Advance(TimeSpan.FromMinutes(5));
        var within = await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);

        rig.Handler.Searches.Count(request => request.UpstreamId == 53).Should().Be(1, "it cools down and is skipped without a request");
        within.Select(release => release.ReleaseId).Should().Equal("g-27", "g-5", "g-62");

        rig.Time.Advance(TimeSpan.FromMinutes(5.5));
        var after = await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);

        rig.Handler.Searches.Count(request => request.UpstreamId == 53).Should().Be(2);
        after.Select(release => release.ReleaseId).Should().Equal("g-27", "g-53", "g-5", "g-62");
    }

    [Fact]
    public async Task A_status_or_an_answer_that_is_not_json_fails_that_upstream_only_and_a_new_failure_cools_it_down_again()
    {
        var rig = new Rig();
        rig.Handler.Modes[27] = Mode.ServerError;
        rig.Handler.Modes[5] = Mode.NotJson;

        var releases = await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);

        releases.Select(release => release.ReleaseId).Should().Equal("g-53", "g-62");
        rig.Logger.Lines.Should().Contain(line => line.Contains("1337x answered 500", StringComparison.Ordinal))
            .And.Contain(line => line.Contains("The Pirate Bay", StringComparison.Ordinal));

        rig.Time.Advance(TimeSpan.FromMinutes(11));
        await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);
        rig.Time.Advance(TimeSpan.FromMinutes(1));
        await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);

        rig.Handler.Searches.Count(request => request.UpstreamId == 27).Should().Be(2, "the second failure started a new cool-down, with no growing back-off");
    }

    [Fact]
    public async Task Explicit_indexer_ids_are_searched_as_given_whatever_the_list_says()
    {
        var rig = new Rig();
        rig.Handler.Modes[99] = Mode.ServerError;

        var releases = await rig.Client.SearchAsync(Row(indexerIds: "50,29,99"), Query, CancellationToken.None);

        rig.Handler.Searches.Select(request => request.UpstreamId).Should().BeEquivalentTo([50, 29, 99], "a disabled indexer and a TV-only one are searched too");
        releases.Select(release => release.ReleaseId).Should().Equal("g-50", "g-29");
        rig.Logger.Lines.Should().ContainSingle(line => line.Contains("#99", StringComparison.Ordinal), "an id the list does not know is named by its number");
    }

    [Fact]
    public async Task The_indexer_list_is_read_once_for_three_queries_and_again_after_ten_minutes()
    {
        var rig = new Rig();

        for (var query = 0; query < 3; query++)
        {
            await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);
        }

        rig.Handler.ListReads.Should().Be(1);

        rig.Time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);

        rig.Handler.ListReads.Should().Be(2);
    }

    [Fact]
    public async Task A_row_whose_address_changed_does_not_reuse_the_old_list()
    {
        var rig = new Rig();

        await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);
        await rig.Client.SearchAsync(Row(url: "http://prowlarr-new:9696"), Query, CancellationToken.None);

        rig.Handler.ListReads.Should().Be(2);
    }

    [Theory]
    [InlineData(Mode.ServerError)]
    [InlineData(Mode.NotJson)]
    [InlineData(Mode.NotAnArray)]
    public async Task A_list_that_cannot_be_read_falls_back_to_the_single_request_for_every_indexer(Mode listMode)
    {
        var rig = new Rig();
        rig.Handler.ListMode = listMode;

        var releases = await rig.Client.SearchAsync(Row(indexerIds: "1,2"), Query, CancellationToken.None);
        await rig.Client.SearchAsync(Row(indexerIds: "1,2"), Query, CancellationToken.None);

        var searches = rig.Handler.Searches;
        searches.Should().HaveCount(2);
        searches[0].Uri.Query.Should().Contain("indexerIds=1&indexerIds=2");
        releases.Should().ContainSingle().Which.ReleaseId.Should().Be("g-all");
        rig.Handler.ListReads.Should().Be(1, "the failure is remembered for ten minutes");
        rig.Logger.Lines.Should().ContainSingle(line => line.Contains("indexer list", StringComparison.Ordinal), "the fall-back is logged once, not on every query");
    }

    [Fact]
    public async Task When_every_upstream_fails_the_search_fails_naming_them()
    {
        var rig = new Rig();

        foreach (var id in new[] { 27, 53, 5, 62 })
        {
            rig.Handler.Modes[id] = Mode.ServerError;
        }

        var search = async () => await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);

        var message = (await search.Should().ThrowAsync<IndexerException>()).Which.Message;
        message.Should().Contain("1337x").And.Contain("RuTracker.org").And.Contain("The Pirate Bay").And.Contain("No Caps Tracker").And.Contain("500");
    }

    [Fact]
    public async Task When_every_upstream_fails_at_once_none_is_left_out_and_the_next_search_asks_them_all_again()
    {
        var rig = new Rig();

        foreach (var id in new[] { 27, 53, 5, 62 })
        {
            rig.Handler.Modes[id] = Mode.ServerError;
        }

        await FluentActions.Awaiting(() => rig.Client.SearchAsync(Row(), Query, CancellationToken.None)).Should().ThrowAsync<IndexerException>();
        await FluentActions.Awaiting(() => rig.Client.SearchAsync(Row(), Query, CancellationToken.None)).Should().ThrowAsync<IndexerException>();

        rig.Handler.Searches.Should().HaveCount(8, "Prowlarr itself may have been down, so no indexer was cooled down");
        rig.Logger.Lines.Should().NotContain(line => line.Contains("left out", StringComparison.Ordinal));

        rig.Handler.Modes.Clear();
        var releases = await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);

        releases.Should().HaveCount(4);
    }

    [Fact]
    public async Task A_failed_read_of_the_list_does_not_replace_a_good_one()
    {
        var rig = new Rig();
        await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);

        rig.Upstreams.StoreList(9, "http://prowlarr:9696", null);
        var releases = await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);

        rig.Handler.ListReads.Should().Be(1);
        rig.Handler.Searches.Should().HaveCount(8).And.OnlyContain(request => request.UpstreamId != null);
        releases.Should().HaveCount(4);
    }

    [Fact]
    public async Task When_every_upstream_is_cooling_down_the_search_fails_without_a_request()
    {
        var rig = new Rig();
        await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);

        foreach (var id in new[] { 27, 53, 5, 62 })
        {
            rig.Upstreams.StartCooldown(9, id);
        }

        var before = rig.Handler.Searches.Count;

        var again = async () => await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);

        var message = (await again.Should().ThrowAsync<IndexerException>()).Which.Message;
        message.Should().Contain("cooling down").And.Contain("RuTracker.org");
        rig.Handler.Searches.Count.Should().Be(before);
    }

    [Fact]
    public async Task A_row_with_no_fitting_indexer_fails_plainly()
    {
        var rig = new Rig();

        var search = async () => await rig.Client.SearchAsync(Row(DownloadProtocol.Usenet, categories: "5000"), Query, CancellationToken.None);

        (await search.Should().ThrowAsync<IndexerException>()).Which.Message.Should().Contain("No enabled Prowlarr indexer has a category of this row");
        rig.Handler.Searches.Should().BeEmpty();
    }

    [Fact]
    public async Task A_usenet_row_searches_the_usenet_indexers_only()
    {
        var rig = new Rig();

        await rig.Client.SearchAsync(Row(DownloadProtocol.Usenet), Query, CancellationToken.None);

        rig.Handler.Searches.Select(request => request.UpstreamId).Should().Equal(61);
    }

    [Fact]
    public async Task Cancelling_the_caller_propagates_and_blames_no_upstream()
    {
        var rig = new Rig();
        rig.Handler.Modes[53] = Mode.Hang;
        using var cancellation = new CancellationTokenSource();

        var search = rig.Client.SearchAsync(Row(), Query, cancellation.Token);
        await rig.Handler.WaitForAsync(() => rig.Handler.Searches.Any(request => request.UpstreamId == 53) && rig.Handler.Completed == 3);
        await cancellation.CancelAsync();

        await FluentActions.Awaiting(() => search).Should().ThrowAsync<OperationCanceledException>();
        rig.Logger.Lines.Should().NotContain(line => line.Contains("left out", StringComparison.Ordinal));

        rig.Handler.Modes[53] = Mode.Ok;
        var releases = await rig.Client.SearchAsync(Row(), Query, CancellationToken.None);

        releases.Select(release => release.ReleaseId).Should().Contain("g-53", "no cool-down was started");
    }

    [Fact]
    public async Task At_most_four_upstreams_are_in_flight_at_once()
    {
        var rig = new Rig();

        foreach (var id in new[] { 1, 2, 3, 4, 5, 6 })
        {
            rig.Handler.Modes[id] = Mode.Gate;
        }

        var search = rig.Client.SearchAsync(Row(indexerIds: "1,2,3,4,5,6"), Query, CancellationToken.None);
        await rig.Handler.WaitForAsync(() => rig.Handler.InFlight == 4);

        rig.Handler.Searches.Should().HaveCount(4, "the fifth waits for a free place");

        rig.Handler.Release(1);
        await rig.Handler.WaitForAsync(() => rig.Handler.Searches.Count == 5);
        rig.Handler.Release(5);
        var releases = await search;

        releases.Should().HaveCount(6);
        rig.Handler.MaxInFlight.Should().Be(4);
    }

    private static Indexer Row(DownloadProtocol protocol = DownloadProtocol.Torrent, string indexerIds = "", string categories = "3000", string url = "http://prowlarr:9696") => new()
    {
        Id = 9,
        Name = "MediaServer",
        Type = "prowlarr",
        Protocol = protocol,
        Settings = $$"""{"url":"{{url}}","apiKey":"{{Key}}","indexerIds":"{{indexerIds}}","categories":"{{categories}}"}""",
    };

    public enum Mode
    {
        Ok,
        Hang,
        ServerError,
        NotJson,
        NotAnArray,
        Gate,
    }

    private sealed class Rig
    {
        public Rig()
        {
            Handler = new FanOutHandler();
            Time = new FakeTimeProvider();
            Logger = new CapturingLogger<ProwlarrSearchClient>();
            Upstreams = new ProwlarrUpstreams(Time);
            Client = new ProwlarrSearchClient(new StaticHttpClientFactory(Handler), new SecretRegistry(), Upstreams, Logger);
        }

        public ProwlarrUpstreams Upstreams { get; }

        public FanOutHandler Handler { get; }

        public FakeTimeProvider Time { get; }

        public CapturingLogger<ProwlarrSearchClient> Logger { get; }

        public ProwlarrSearchClient Client { get; }
    }

    /// <summary>A body that tells its owner once it has been written out, that is, read by the client.</summary>
    private sealed class SignalingContent(string body, Action onRead) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(body)).ConfigureAwait(false);
            onRead();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = -1;

            return false;
        }
    }

    private sealed record Seen(Uri Uri, string? Key, int? UpstreamId);

    private sealed class FanOutHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<Seen> _requests = new();
        private readonly SemaphoreSlim _hold = new(0);
        private readonly Lock _waitGate = new();
        private readonly List<(Func<bool> Condition, TaskCompletionSource Signal)> _waiters = [];
        private int _completed;
        private int _listReads;
        private int _inFlight;
        private int _maxInFlight;

        public ConcurrentDictionary<int, Mode> Modes { get; } = new();

        public Mode ListMode { get; set; }

        public IReadOnlyList<Seen> Requests => [.. _requests];

        public IReadOnlyList<Seen> Searches => [.. _requests.Where(request => request.Uri.AbsolutePath == "/api/v1/search")];

        public int ListReads => Volatile.Read(ref _listReads);

        public int InFlight => Volatile.Read(ref _inFlight);

        public int MaxInFlight => Volatile.Read(ref _maxInFlight);

        public int Completed => Volatile.Read(ref _completed);

        public void Release(int count) => _hold.Release(count);

        /// <summary>Completes when the condition holds, checked again each time the handler sees a request or finishes an answer.</summary>
        public Task WaitForAsync(Func<bool> condition)
        {
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            lock (_waitGate)
            {
                if (condition())
                {
                    return Task.CompletedTask;
                }

                _waiters.Add((condition, signal));
            }

            return signal.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            request.Headers.TryGetValues("X-Api-Key", out var keys);
            var parameters = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            var ids = parameters.Where(part => part.StartsWith("indexerIds=", StringComparison.Ordinal)).Select(part => int.Parse(part["indexerIds=".Length..], System.Globalization.CultureInfo.InvariantCulture)).ToList();
            var upstream = ids.Count == 1 ? ids[0] : (int?)null;
            _requests.Enqueue(new Seen(uri, keys?.SingleOrDefault(), upstream));
            Notify();

            if (uri.AbsolutePath == "/api/v1/indexer")
            {
                Interlocked.Increment(ref _listReads);

                return Answer(ListMode, TorznabFixtures.Read("prowlarr-indexers.json"));
            }

            var behaviour = upstream is { } id && Modes.TryGetValue(id, out var chosen) ? chosen : Torznab();

            switch (behaviour)
            {
                case Mode.Hang:
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                    break;
                case Mode.Gate:
                    var now = Interlocked.Increment(ref _inFlight);
                    InterlockedMax(ref _maxInFlight, now);
                    Notify();
                    await _hold.WaitAsync(cancellationToken).ConfigureAwait(false);
                    Interlocked.Decrement(ref _inFlight);
                    Notify();
                    break;
            }

            var answer = Answer(behaviour is Mode.Hang or Mode.Gate ? Mode.Ok : behaviour, Releases(upstream));

            if (answer.StatusCode == HttpStatusCode.OK)
            {
                // Counted once the client has read the whole body, so a test can wait for "answered and read".
                answer.Content = new SignalingContent(await answer.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false), () =>
                {
                    Interlocked.Increment(ref _completed);
                    Notify();
                });
                answer.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            }

            return answer;
        }

        private static Mode Torznab() => Mode.Ok;

        private void Notify()
        {
            lock (_waitGate)
            {
                foreach (var waiter in _waiters.Where(waiter => waiter.Condition()).ToList())
                {
                    waiter.Signal.TrySetResult();
                    _waiters.Remove(waiter);
                }
            }
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int seen;

            do
            {
                seen = Volatile.Read(ref target);
            }
            while (value > seen && Interlocked.CompareExchange(ref target, value, seen) != seen);
        }

        private static string Releases(int? upstream) =>
            $$"""[{"guid":"g-{{(upstream?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "all")}}","title":"Daft Punk - Discovery {{upstream}}","protocol":"torrent","seeders":5,"indexer":"Upstream"}]""";

        private static HttpResponseMessage Answer(Mode behaviour, string body) => behaviour switch
        {
            Mode.ServerError => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            Mode.NotJson => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>nope</html>", Encoding.UTF8, "text/html") },
            Mode.NotAnArray => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"message\":\"nope\"}", Encoding.UTF8, "application/json") },
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") },
        };
    }
}

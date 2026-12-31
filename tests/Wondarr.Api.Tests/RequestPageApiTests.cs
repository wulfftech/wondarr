using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Wondarr.Api.Requests;
using Wondarr.Core.Albums;
using Wondarr.Core.Domain;
using Wondarr.Core.Identity;
using Wondarr.Core.Metadata;
using Wondarr.Core.Metadata.Deezer;
using Wondarr.Core.Persistence;
using Wondarr.Core.Plex;
using Wondarr.Core.Requests;
using Xunit;

namespace Wondarr.Api.Tests;

/// <summary>
/// The request page over HTTP (ADR-0015), most of it about what a requester must not be able to do: reach the
/// main app, read the API key or the library, touch somebody else's request, or get around the limit, the
/// approval or the rate limits. plex.tv, MusicBrainz and Deezer are fakes.
/// </summary>
public sealed class RequestPageApiTests : IDisposable
{
    private const string Machine = "machine-1";
    private const string RecordingId = "0b6f1a52-6a0e-4c0c-9a51-3f5a5c0d1e11";
    private const string HeldRecordingId = "5d1f7c2e-2f0b-4f7e-8a65-0c3f8a9b2c22";
    private const string LibraryPath = "/music/secret-folder/held.flac";

    private const string SessionCookie = "WondarrRequest";
    private const string SignInCookie = "WondarrRequestSignIn";

    private readonly IPlexTvClient _tv = Substitute.For<IPlexTvClient>();
    private readonly IPlexServerClient _server = Substitute.For<IPlexServerClient>();
    private readonly IIdentityResolver _identities = Substitute.For<IIdentityResolver>();
    private readonly IDeezerClient _deezer = Substitute.For<IDeezerClient>();
    private readonly IAlbumService _albums = Substitute.For<IAlbumService>();
    private readonly WondarrAppFactory _factory;
    private readonly List<string> _seen = [];

    public RequestPageApiTests()
    {
        _factory = new WondarrAppFactory(configureServices: services =>
        {
            services.RemoveAll<IPlexTvClient>();
            services.RemoveAll<IPlexServerClient>();
            services.RemoveAll<IAlbumService>();
            services.AddSingleton(_tv);
            services.AddSingleton(_server);
            services.AddSingleton(_identities);
            services.AddSingleton(_deezer);
            services.AddSingleton(_albums);
        });

        _tv.CreatePinAsync(default!, default).ReturnsForAnyArgs(
            new PlexPin(4242, "CODE", DateTimeOffset.UtcNow.AddMinutes(15), "https://app.plex.tv/auth#?code=CODE"));
        _tv.GetServersAsync(default!, default!, default).ReturnsForAnyArgs(
            [new PlexServer("Server", Machine, false, "server-token", null, [])]);

        _identities.GetIdentityAsync(RecordingId, null, Arg.Any<CancellationToken>()).Returns(Identity(RecordingId, "Glasshouse"));
        _identities.SearchPartialAsync(default!, default, default).ReturnsForAnyArgs(new PartialSearch<SongCandidate>(
            [
                new SongCandidate { Source = "musicbrainz", MbRecordingId = RecordingId, Title = "Glasshouse", ArtistCredit = "The Tin Meridians" },
                new SongCandidate { Source = "musicbrainz", MbRecordingId = HeldRecordingId, Title = "Held", ArtistCredit = "The Tin Meridians" },
            ],
            []));
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task While_the_page_is_off_nothing_under_request_exists()
    {
        using var client = Browser();

        foreach (var path in new[] { "/request", "/request/", "/request/api/me", "/request/api/anything" })
        {
            (await client.GetAsync(Path(path))).StatusCode.Should().Be(HttpStatusCode.NotFound, path);
        }

        (await client.PostAsync(Path("/request/api/signin"), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Signing_in_sends_the_browser_to_plex_and_back_and_only_then_opens_the_api()
    {
        await TurnOnAsync();
        using var client = Browser();
        (await client.GetAsync(Path("/request/api/me"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var start = await PostAsync(client, "signin");
        start.GetProperty("authUrl").GetString().Should()
            .Be("https://app.plex.tv/auth#?code=CODE&forwardUrl=http%3A%2F%2Flocalhost%2Frequest%2F");

        _tv.CheckPinAsync(4242, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new PlexPinStatus(false, null));
        (await PostAsync(client, "signin/check")).GetProperty("status").GetString().Should().Be("pending");
        (await client.GetAsync(Path("/request/api/me"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        Account(1001);
        (await PostAsync(client, "signin/check")).GetProperty("status").GetString().Should().Be("signedIn");
        (await GetAsync(client, "me")).GetProperty("songsLeft").GetInt32().Should().Be(20);

        _seen.Should().NotContain(body => body.Contains("plex-token", StringComparison.Ordinal)
            || body.Contains("server-token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Only_the_browser_that_started_a_sign_in_can_finish_it()
    {
        await TurnOnAsync();
        Account(1001);
        using var first = Browser();
        using var second = Browser();
        await PostAsync(first, "signin");

        (await PostAsync(second, "signin/check")).GetProperty("status").GetString().Should().Be("expired");

        using var forged = new HttpRequestMessage(HttpMethod.Post, Path("/request/api/signin/check"));
        forged.Headers.Add("Cookie", $"{SignInCookie}=4242");
        using var plain = Browser(handleCookies: false);
        var answer = await (await plain.SendAsync(forged)).Content.ReadFromJsonAsync<JsonElement>();
        answer.GetProperty("status").GetString().Should().Be("expired");
        await _tv.DidNotReceiveWithAnyArgs().CheckPinAsync(default, default!, default);
    }

    [Fact]
    public async Task The_session_cookie_is_scoped_hidden_from_scripts_and_cleared_by_signing_out()
    {
        await TurnOnAsync();
        Account(1001);
        using var client = Browser();
        await PostAsync(client, "signin");
        using var signedIn = await client.PostAsync(Path("/request/api/signin/check"), null);

        Cookie(signedIn, SessionCookie).ToLowerInvariant()
            .Should().Contain("path=/request").And.Contain("httponly").And.Contain("samesite=lax");

        using var signedOut = await client.PostAsync(Path("/request/api/signout"), null);
        signedOut.StatusCode.Should().Be(HttpStatusCode.NoContent);
        Cookie(signedOut, SessionCookie).Should().Contain("expires=Thu, 01 Jan 1970");
        (await client.GetAsync(Path("/request/api/me"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>Every route that answers without a login or a key, so a new one is a decision and not an accident.</summary>
    private static readonly string[] OpenRoutes =
    [
        "docs/{documentName?}", "docs/{documentName}/openapi.json", "docs/favicon.svg", "docs/scalar.aspnetcore.js", "docs/scalar.js",
        "login", "login/password", "login/proxy", "login/setup", "login/windows", "login/windows/check", "logout", "ping",
        "api/v1/slskd/webhook", // It checks a secret of its own.
        "request/api/signin", "request/api/signin/check", "request/api/signout", "request/{*path:nonfile}",
    ];

    [Fact]
    public async Task A_requesters_cookie_opens_no_route_of_the_main_app()
    {
        await TurnOnAsync();
        var session = await SessionCookieAsync(1001);
        var ticket = session.Split('=', 2)[1];

        // Under its own name, and passed off as the main app's cookie. A browser would send neither: the cookie's
        // path keeps it to /request.
        string[] cookies = [session, $"WondarrAuth={ticket}"];
        using var client = Browser(handleCookies: false, address: "8.8.8.8");
        var open = new SortedSet<string>(StringComparer.Ordinal);
        var tried = 0;

        foreach (var endpoint in _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var pattern = endpoint.RoutePattern.RawText!.TrimStart('/');

            if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            {
                open.Add(pattern);
                continue;
            }

            if (pattern.StartsWith("request/api/", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET", "POST"])
            {
                foreach (var cookie in cookies)
                {
                    var path = Example(endpoint.RoutePattern);
                    using var request = new HttpRequestMessage(new HttpMethod(method), Path(path));
                    request.Headers.Add("Cookie", cookie);
                    using var response = await client.SendAsync(request);
                    tried++;

                    // 302 is the UI policy's way of saying it: off to the login page. A 404 or a 405 would mean the
                    // request got past the authorization, or never reached the route, and proves nothing.
                    var refused = response.StatusCode == HttpStatusCode.Unauthorized
                        || (response.StatusCode == HttpStatusCode.Found
                            && response.Headers.Location!.ToString().Contains("/login", StringComparison.Ordinal));
                    refused.Should().BeTrue($"{method} /{path} answered {(int)response.StatusCode}");
                    (await response.Content.ReadAsStringAsync()).Should().NotContain(_factory.ApiKey);
                }
            }
        }

        tried.Should().BeGreaterThan(300, "the route table holds the whole API");
        open.Should().BeEquivalentTo(OpenRoutes);
    }

    [Fact]
    public async Task A_requesters_cookie_does_not_open_the_event_stream()
    {
        await TurnOnAsync();
        var session = await SessionCookieAsync(1001);
        await using var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, "signalr/events"), options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                options.Headers.Add("Cookie", session);
            })
            .Build();

        var start = () => connection.StartAsync();

        (await start.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>A path that matches a route: each parameter gets a value its constraint takes.</summary>
    private static string Example(RoutePattern pattern) => string.Join(
        '/',
        pattern.PathSegments.Select(segment => string.Concat(segment.Parts.Select(part => part switch
        {
            RoutePatternLiteralPart literal => literal.Content,
            RoutePatternSeparatorPart separator => separator.Content,
            RoutePatternParameterPart parameter when parameter.ParameterPolicies.Any(policy => policy.Content is "long" or "int") => "1",
            _ => "x",
        }))));

    [Fact]
    public async Task The_api_key_does_not_open_the_requester_api()
    {
        await TurnOnAsync();
        using var client = Browser();
        client.DefaultRequestHeaders.Add("X-Api-Key", _factory.ApiKey);

        (await client.GetAsync(Path("/request/api/me"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync(Path($"/request/api/requests?apikey={_factory.ApiKey}"))).StatusCode
            .Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task No_answer_carries_the_api_key_or_anything_of_the_library_beyond_a_status()
    {
        await TurnOnAsync();
        var held = await HeldSongAsync();
        using var client = await SignedInAsync(1001);

        var results = await GetAsync(client, "search?kind=song&term=glasshouse");
        results[0].GetProperty("status").ValueKind.Should().Be(JsonValueKind.Null);
        results[1].GetProperty("status").GetString().Should().Be("available");
        results[1].EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo(
            "kind", "source", "id", "title", "artist", "coverUrl", "durationMs", "year", "type", "versions", "deezerId", "isrc", "status");

        await RequestAsync(client, RecordingId);
        (await RequestAsync(client, HeldRecordingId)).GetProperty("status").GetString().Should().Be("available");
        var own = await GetAsync(client, "requests");
        own[0].EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo(
            "id", "kind", "title", "artist", "coverUrl", "status", "have", "total", "createdAt");

        _seen.Should().NotBeEmpty();
        _seen.Should().NotContain(body => body.Contains(_factory.ApiKey, StringComparison.OrdinalIgnoreCase));
        _seen.Should().NotContain(body => body.Contains("secret-folder", StringComparison.Ordinal));
        _seen.Should().NotContain(body => body.Contains("songId", StringComparison.OrdinalIgnoreCase));
        held.Should().BePositive();
    }

    [Fact]
    public async Task A_requester_cannot_see_or_cancel_anothers_request()
    {
        await TurnOnAsync();
        using var first = await SignedInAsync(1001);
        using var second = await SignedInAsync(1002);
        await RequestAsync(first, RecordingId);
        var id = (await GetAsync(first, "requests"))[0].GetProperty("id").GetInt64();

        (await GetAsync(second, "requests")).GetArrayLength().Should().Be(0);
        (await GetAsync(second, "search?kind=song&term=x"))[0].GetProperty("status").ValueKind.Should().Be(JsonValueKind.Null);
        (await second.DeleteAsync(Path($"/request/api/requests/{id}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await GetAsync(first, "requests")).GetArrayLength().Should().Be(1);
        (await first.DeleteAsync(Path($"/request/api/requests/{id}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await GetAsync(first, "requests")).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Fields_the_client_makes_up_change_neither_the_approval_nor_the_count()
    {
        await TurnOnAsync();
        using var client = await SignedInAsync(1001);

        using var response = await client.PostAsJsonAsync(Path("/request/api/requests"), new
        {
            kind = "song",
            source = "musicbrainz",
            id = RecordingId,
            songCount = 0,
            state = "approved",
            status = "approved",
            approval = "auto",
            requesterId = 99,
            title = "Something else",
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var saved = await ReadAsync(database => database.MusicRequests.Include(row => row.Requester).SingleAsync());
        (saved.State, saved.SongCount, saved.Title, saved.Requester.ExternalId, saved.Requester.Approval)
            .Should().Be((MusicRequestState.Requested, 1, "Glasshouse", "1001", RequestApproval.Ask));
    }

    [Fact]
    public async Task Past_the_weekly_limit_a_request_is_refused_with_the_numbers()
    {
        await TurnOnAsync(limit: 2);
        using var client = await SignedInAsync(1001);
        Artist(songs: 3);

        using var response = await client.PostAsJsonAsync(Path("/request/api/requests"), new { kind = "artist", source = "deezer", id = "9" });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString()
            .Should().Be("3 songs, 2 left this week");
        (await GetAsync(client, "me")).GetProperty("songsLeft").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task Turning_a_persons_access_off_ends_their_session_at_once()
    {
        await TurnOnAsync();
        using var client = await SignedInAsync(1001);
        using var owner = Owner();
        var id = (await owner.GetFromJsonAsync<JsonElement>(Path("/api/v1/requester")))[0].GetProperty("id").GetInt64();

        using var saved = await owner.PutAsJsonAsync(
            Path($"/api/v1/requester/{id}"), new { enabled = false });

        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync(Path("/request/api/me"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("""{"kind":7,"source":"musicbrainz","id":"0b6f1a52-6a0e-4c0c-9a51-3f5a5c0d1e11"}""")]
    [InlineData("""{"kind":3,"source":"deezer","id":"9"}""")]
    [InlineData("""{"kind":-1,"source":"deezer","id":"9"}""")]
    [InlineData("""{"kind":"playlist","source":"deezer","id":"9"}""")]
    [InlineData("""{"kind":"song","source":"deezer","id":"9 9"}""")]
    public async Task A_request_for_something_that_does_not_exist_is_a_400_and_stored_nowhere(string body)
    {
        await TurnOnAsync();
        Artist(songs: 3);
        using var client = await SignedInAsync(1001);

        using var response = await client.PostAsync(Path("/request/api/requests"), SongApiTests.Json(body));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadAsync(database => database.MusicRequests.CountAsync())).Should().Be(0);
    }

    [Theory]
    [InlineData("kind=7&term=x")]
    [InlineData("kind=song&term=")]
    [InlineData("kind=song")]
    public async Task A_search_that_cannot_be_one_is_a_400(string query)
    {
        await TurnOnAsync();
        using var client = await SignedInAsync(1001);

        (await client.GetAsync(Path("/request/api/search?" + query))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync(Path("/request/api/search?kind=song&term=" + new string('x', 201)))).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("AB/../track1")]
    [InlineData("ABC12345678?")]
    [InlineData("ABC1234567#8")]
    [InlineData("AB1234567890123")]
    [InlineData("123456789012")]
    public async Task A_preview_takes_only_what_can_be_an_isrc(string isrc)
    {
        await TurnOnAsync();
        using var client = await SignedInAsync(1001);

        (await client.GetAsync(Path("/request/api/preview?isrc=" + Uri.EscapeDataString(isrc)))).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
        await _deezer.DidNotReceiveWithAnyArgs().GetTrackByIsrcAsync(default!, default);
    }

    [Fact]
    public async Task Turning_access_off_during_a_lookup_refuses_the_request_that_was_on_its_way()
    {
        await TurnOnAsync();
        using var client = await SignedInAsync(1001);
        using var owner = Owner();
        _identities.GetIdentityAsync(RecordingId, null, Arg.Any<CancellationToken>()).Returns(async Task<SongIdentity?> (_) =>
        {
            using var saved = await owner.PutAsJsonAsync(Path("/api/v1/requester/1"), new { enabled = false });
            saved.StatusCode.Should().Be(HttpStatusCode.OK);

            return Identity(RecordingId, "Glasshouse");
        });

        using var response = await client.PostAsJsonAsync(
            Path("/request/api/requests"), new { kind = "song", source = "musicbrainz", id = RecordingId });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await ReadAsync(database => database.MusicRequests.CountAsync())).Should().Be(0);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("https", true)]
    public async Task Both_cookies_are_secure_when_the_browser_came_over_https(string? forwardedProto, bool secure)
    {
        await TurnOnAsync();
        Account(1001);
        using var client = Browser(handleCookies: false);

        if (forwardedProto is not null)
        {
            client.DefaultRequestHeaders.Add("X-Forwarded-Proto", forwardedProto);
        }

        using var start = await client.PostAsync(Path("/request/api/signin"), null);
        var pin = Cookie(start, SignInCookie);
        using var check = new HttpRequestMessage(HttpMethod.Post, Path("/request/api/signin/check"));
        check.Headers.Add("Cookie", pin.Split(';')[0]);
        using var signedIn = await client.SendAsync(check);

        foreach (var cookie in new[] { pin, Cookie(signedIn, SessionCookie) })
        {
            cookie.Split(';').Any(part => part.Trim().Equals("secure", StringComparison.OrdinalIgnoreCase)).Should().Be(secure, cookie);
        }
    }

    [Theory]
    [InlineData("Origin", "https://evil.example")]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Sec-Fetch-Site", "same-site")]
    [InlineData(null, null)]
    public async Task A_write_from_another_site_is_refused(string? header, string? value)
    {
        await TurnOnAsync();
        using var client = await SignedInAsync(1001);
        client.DefaultRequestHeaders.Remove("Origin");

        if (header is not null)
        {
            client.DefaultRequestHeaders.Add(header, value);
        }

        using var response = await client.PostAsJsonAsync(
            Path("/request/api/requests"), new { kind = "song", source = "musicbrainz", id = RecordingId });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ReadAsync(database => database.MusicRequests.CountAsync())).Should().Be(0);
    }

    [Fact]
    public async Task Searches_are_limited_per_requester()
    {
        await TurnOnAsync();
        using var client = await SignedInAsync(1001);
        using var other = await SignedInAsync(1002);

        for (var search = 0; search < RequestPageLimits.SearchesPerMinute; search++)
        {
            (await client.GetAsync(Path("/request/api/search?kind=song&term=x"))).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var refused = await client.GetAsync(Path("/request/api/search?kind=song&term=x"));
        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        refused.Headers.RetryAfter!.Delta.Should().BePositive();
        (await other.GetAsync(Path("/request/api/search?kind=song&term=x"))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_requester_searches_one_thing_at_a_time()
    {
        await TurnOnAsync();
        using var client = await SignedInAsync(1001);
        var held = new TaskCompletionSource<PartialSearch<SongCandidate>>();
        _identities.SearchPartialAsync("slow", Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(held.Task);
        var slow = client.GetAsync(Path("/request/api/search?kind=song&term=slow"));

        await WaitAsync(() => Task.FromResult(_identities.ReceivedCalls().Any(call => Equals(call.GetArguments().FirstOrDefault(), "slow"))));
        (await client.GetAsync(Path("/request/api/search?kind=song&term=x"))).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

        held.SetResult(new PartialSearch<SongCandidate>([], []));
        (await slow).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync(Path("/request/api/search?kind=song&term=x"))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Sign_ins_are_limited_per_address()
    {
        await TurnOnAsync();

        for (var attempt = 0; attempt < RequestPageLimits.SignInStartsPerMinute; attempt++)
        {
            using var client = Browser(address: "192.168.1.20");
            (await client.PostAsync(Path("/request/api/signin"), null)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var same = Browser(address: "192.168.1.20");
        (await same.PostAsync(Path("/request/api/signin"), null)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        using var other = Browser(address: "192.168.1.21");
        (await other.PostAsync(Path("/request/api/signin"), null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Sign_in_checks_are_limited_per_address_and_a_made_up_forwarded_address_does_not_help()
    {
        await TurnOnAsync();
        using var client = Browser(address: "192.168.1.20");

        for (var check = 0; check < RequestPageLimits.SignInChecksPerMinute; check++)
        {
            (await client.PostAsync(Path("/request/api/signin/check"), null)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.9");
        (await client.PostAsync(Path("/request/api/signin/check"), null)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task New_requests_and_previews_are_limited_per_requester()
    {
        await TurnOnAsync(limit: 0);
        using var client = await SignedInAsync(1001);
        using var other = await SignedInAsync(1002);
        _deezer.GetFreshPreviewUrlAsync(default, default).ReturnsForAnyArgs("https://preview.test/1.mp3");

        async Task<HttpStatusCode> AskAsync(HttpClient who)
        {
            using var response = await who.PostAsJsonAsync(
                Path("/request/api/requests"), new { kind = "song", source = "musicbrainz", id = RecordingId });

            return response.StatusCode;
        }

        async Task<HttpStatusCode> PlayAsync(HttpClient who) =>
            (await who.GetAsync(Path("/request/api/preview?deezerId=1"))).StatusCode;

        for (var turn = 0; turn < RequestPageLimits.RequestsPerMinute; turn++)
        {
            (await AskAsync(client)).Should().Be(HttpStatusCode.OK);
        }

        for (var turn = 0; turn < RequestPageLimits.PreviewsPerMinute; turn++)
        {
            (await PlayAsync(client)).Should().Be(HttpStatusCode.OK);
        }

        (await AskAsync(client)).Should().Be(HttpStatusCode.TooManyRequests);
        (await PlayAsync(client)).Should().Be(HttpStatusCode.TooManyRequests);
        (await AskAsync(other)).Should().Be(HttpStatusCode.OK);
        (await PlayAsync(other)).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Plex_being_down_is_said_without_repeating_what_plex_answered()
    {
        await TurnOnAsync();
        _tv.CreatePinAsync(default!, default).ReturnsForAnyArgs(Task.FromException<PlexPin>(new PlexException("internal detail")));
        using var client = Browser();

        using var response = await client.PostAsync(Path("/request/api/signin"), null);

        response.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("internal detail");
    }

    [Fact]
    public async Task An_approved_request_becomes_a_wanted_song_and_the_requester_sees_it()
    {
        await TurnOnAsync();
        using var client = await SignedInAsync(1001);
        using var owner = Owner();
        await RequestAsync(client, RecordingId);

        var status = await owner.GetFromJsonAsync<JsonElement>(Path("/api/v1/request/status"));
        (status.GetProperty("enabled").GetBoolean(), status.GetProperty("pending").GetInt32()).Should().Be((true, 1));
        var pending = (await owner.GetFromJsonAsync<JsonElement>(Path("/api/v1/request"))).GetProperty("records")[0];
        pending.GetProperty("requesterName").GetString().Should().Be("User 1001");
        var id = pending.GetProperty("id").GetInt64();

        (await owner.PostAsync(Path($"/api/v1/request/{id}/approve"), null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await owner.PostAsync(Path($"/api/v1/request/{id}/approve"), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        await WaitAsync(async () => (await GetAsync(client, "requests"))[0].GetProperty("status").GetString() == "searching");

        var song = await ReadAsync(database => database.Songs.SingleAsync());
        (song.MbRecordingId, song.AddedBy, song.Monitored).Should().Be((RecordingId, $"request:{id}", true));
        var history = await owner.GetFromJsonAsync<JsonElement>(Path("/api/v1/request?pending=false"));
        history.GetProperty("records")[0].GetProperty("status").GetString().Should().Be("searching");
    }

    [Fact]
    public async Task A_declined_request_says_so_and_adds_nothing()
    {
        await TurnOnAsync();
        using var client = await SignedInAsync(1001);
        using var owner = Owner();
        await RequestAsync(client, RecordingId);
        var id = (await GetAsync(client, "requests"))[0].GetProperty("id").GetInt64();

        (await owner.PostAsync(Path($"/api/v1/request/{id}/decline"), null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await GetAsync(client, "requests"))[0].GetProperty("status").GetString().Should().Be("declined");
        (await ReadAsync(database => database.Songs.CountAsync())).Should().Be(0);
    }

    [Fact]
    public async Task Turning_the_page_on_warns_at_once_while_the_app_opens_without_a_login()
    {
        await TurnOnAsync();
        using var owner = Owner();
        (await owner.GetStringAsync(Path("/ping"))).Should().NotBeNull();

        using var saved = await owner.PutAsJsonAsync(
            Path("/api/v1/request/settings"),
            new { enabled = true, newRequesterApproval = "ask", newRequesterWeeklySongLimit = 20 });
        saved.StatusCode.Should().Be(HttpStatusCode.OK);

        await WaitAsync(async () =>
        {
            using var response = await owner.GetAsync(Path("/api/v1/health"));
            var checks = await response.Content.ReadFromJsonAsync<JsonElement>();

            return checks.EnumerateArray().Any(check =>
                check.GetProperty("source").GetString() == "RequestPageAccessHealthCheck"
                && check.GetProperty("type").GetString() == "warning");
        });
    }

    [Fact]
    public async Task The_owners_endpoints_need_the_api_key_and_name_a_bad_field()
    {
        using var anonymous = Browser();

        foreach (var path in new[] { "request", "request/status", "request/settings", "requester" })
        {
            (await anonymous.GetAsync(Path("/api/v1/" + path))).StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
        }

        using var owner = Owner();
        using var refused = await owner.PutAsJsonAsync(
            Path("/api/v1/request/settings"),
            new { enabled = true, newRequesterApproval = "ask", newRequesterWeeklySongLimit = 20 });

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, "no Plex server is selected");
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").TryGetProperty("enabled", out _).Should().BeTrue();
        (await owner.PutAsJsonAsync(Path("/api/v1/requester/424242"), new { approval = "ask", weeklySongLimit = 1, enabled = true }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static Uri Path(string path) => new(path, UriKind.Relative);

    private static string Cookie(HttpResponseMessage response, string name) =>
        response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(name + "=", StringComparison.Ordinal));

    private static SongIdentity Identity(string mbid, string title) => new()
    {
        Source = "musicbrainz",
        MbRecordingId = mbid,
        Title = title,
        ArtistCredit = "The Tin Meridians",
        Artists = [new IdentityArtist("The Tin Meridians", null, null, null, ArtistRole.Main, 0)],
    };

    private static async Task WaitAsync(Func<Task<bool>> done)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (await done())
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("It did not happen within ten seconds.");
    }

    private HttpClient Owner()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", _factory.ApiKey);

        return client;
    }

    /// <summary>A browser on the page: it keeps cookies and names its origin.</summary>
    private HttpClient Browser(bool handleCookies = true, string address = "192.168.1.10")
    {
        var client = _factory.CreateClient(
            new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = handleCookies }, address);
        client.DefaultRequestHeaders.Add("Origin", "http://localhost");

        return client;
    }

    private void Account(long id)
    {
        _tv.CheckPinAsync(4242, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PlexPinStatus(false, "plex-token-" + id));
        _tv.GetAccountAsync("plex-token-" + id, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PlexAccount(id, "User " + id));
    }

    private async Task<HttpClient> SignedInAsync(long account)
    {
        Account(account);
        var client = Browser();
        await PostAsync(client, "signin");
        (await PostAsync(client, "signin/check")).GetProperty("status").GetString().Should().Be("signedIn");

        return client;
    }

    private async Task<string> SessionCookieAsync(long account)
    {
        Account(account);
        using var client = Browser();
        await PostAsync(client, "signin");
        using var response = await client.PostAsync(Path("/request/api/signin/check"), null);

        return Cookie(response, SessionCookie).Split(';')[0];
    }

    private void Artist(int songs)
    {
        _deezer.GetArtistAsync(9, Arg.Any<CancellationToken>()).Returns(new DeezerArtistSearchHit { Id = 9, Name = "Velvet Abacus" });
        _deezer.GetArtistTopAsync(9, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new DeezerTrackPage
        {
            Data = [.. Enumerable.Range(1, songs).Select(id => new DeezerTrack { Id = id, Title = "Song " + id })],
        });
    }

    private async Task<JsonElement> RequestAsync(HttpClient client, string recordingId)
    {
        using var response = await client.PostAsJsonAsync(
            Path("/request/api/requests"), new { kind = "song", source = "musicbrainz", id = recordingId });

        return await ReadAsync(response);
    }

    private async Task<JsonElement> PostAsync(HttpClient client, string path)
    {
        using var response = await client.PostAsync(Path("/request/api/" + path), null);

        return await ReadAsync(response);
    }

    private async Task<JsonElement> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(Path("/request/api/" + path));

        return await ReadAsync(response);
    }

    private async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        _seen.Add(body);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();

        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    private async Task<T> ReadAsync<T>(Func<WondarrDbContext, Task<T>> read)
    {
        await using var scope = _factory.Services.CreateAsyncScope();

        return await read(scope.ServiceProvider.GetRequiredService<WondarrDbContext>());
    }

    private async Task TurnOnAsync(int limit = 20)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingsRepository>();
        await settings.SetAsync(
            PlexConnectionService.SettingKey,
            new PlexConnectionSettings { ClientIdentifier = "client", MachineIdentifier = Machine, ServerUrl = "http://plex.test:32400" },
            CancellationToken.None);
        await scope.ServiceProvider.GetRequiredService<IRequestSettingsService>().UpdateAsync(
            new RequestSettings { Enabled = true, NewRequesterWeeklySongLimit = limit }, CancellationToken.None);
    }

    private async Task<long> HeldSongAsync()
    {
        var id = await SongApiTests.SeedSongAsync(_factory, "Held", HeldRecordingId, monitored: true);
        _identities.GetIdentityAsync(HeldRecordingId, null, Arg.Any<CancellationToken>()).Returns(Identity(HeldRecordingId, "Held"));

        await using var scope = _factory.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<WondarrDbContext>();
        database.SongFiles.Add(new SongFile
        {
            SongId = id,
            Path = LibraryPath,
            Codec = "flac",
            Container = "flac",
            QualityId = 1,
            SourceType = "manual",
        });
        await database.SaveChangesAsync();

        return id;
    }
}

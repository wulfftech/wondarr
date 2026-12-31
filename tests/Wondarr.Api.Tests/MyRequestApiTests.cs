using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Wondarr.Api.Authentication;
using Wondarr.Api.Requests;
using Wondarr.Core.Albums;
using Wondarr.Core.Domain;
using Wondarr.Core.Identity;
using Wondarr.Core.Metadata;
using Wondarr.Core.Metadata.Deezer;
using Wondarr.Core.Persistence;
using Wondarr.Core.Requests;
using Xunit;

namespace Wondarr.Api.Tests;

/// <summary>
/// Requests by signed-in users (ADR-0017). Who the user is comes from two claims; the test puts them on the
/// caller from headers, beside the API key that gets the call in. MusicBrainz and Deezer are fakes.
/// </summary>
public sealed class MyRequestApiTests : IDisposable
{
    private const string RecordingId = "0b6f1a52-6a0e-4c0c-9a51-3f5a5c0d1e11";
    private const string AccountHeader = "X-Test-Account";
    private const string NameHeader = "X-Test-Name";

    private readonly IIdentityResolver _identities = Substitute.For<IIdentityResolver>();
    private readonly IDeezerClient _deezer = Substitute.For<IDeezerClient>();
    private readonly IAlbumService _albums = Substitute.For<IAlbumService>();
    private readonly WondarrAppFactory _factory;

    public MyRequestApiTests()
    {
        _factory = new WondarrAppFactory(configureServices: services =>
        {
            services.RemoveAll<IAlbumService>();
            services.AddSingleton(_identities);
            services.AddSingleton(_deezer);
            services.AddSingleton(_albums);
            services.AddHttpContextAccessor();
            services.AddSingleton<IClaimsTransformation, HeaderAccount>();
        });

        _identities.GetIdentityAsync(RecordingId, null, Arg.Any<CancellationToken>()).Returns(new SongIdentity
        {
            Source = "musicbrainz",
            MbRecordingId = RecordingId,
            Title = "Glasshouse",
            ArtistCredit = "The Tin Meridians",
            Artists = [new IdentityArtist("The Tin Meridians", null, null, null, ArtistRole.Main, 0)],
        });
        _identities.SearchPartialAsync(default!, default, default).ReturnsForAnyArgs(new PartialSearch<SongCandidate>(
            [new SongCandidate { Source = "musicbrainz", MbRecordingId = RecordingId, Title = "Glasshouse", ArtistCredit = "The Tin Meridians" }],
            []));
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task A_first_use_makes_the_users_requester_and_later_ones_keep_its_name_current()
    {
        using var client = User(7, "alex");

        (await ReadAsync(await client.GetAsync(Url("/me")))).GetProperty("songsLeft").GetInt32().Should().Be(20);
        using var renamed = User(7, "sam");
        await ReadAsync(await renamed.GetAsync(Url("/me")));

        var saved = await DatabaseAsync(database => database.Requesters.AsNoTracking().SingleAsync());
        (saved.Provider, saved.ExternalId, saved.Name, saved.Approval)
            .Should().Be((Requester.AccountProvider, "7", "sam", RequestApproval.Ask));

        using var owner = Owner();
        var listed = (await owner.GetFromJsonAsync<JsonElement>(new Uri("/api/v1/requester", UriKind.Relative)))[0];
        listed.GetProperty("provider").GetString().Should().Be("account");
    }

    [Fact]
    public async Task A_user_searches_asks_and_cancels_and_nobody_else_sees_it()
    {
        using var first = User(1, "alex");
        using var second = User(2, "sam");

        var results = await ReadAsync(await first.GetAsync(Url("/search?kind=song&term=glass")));
        results[0].GetProperty("status").ValueKind.Should().Be(JsonValueKind.Null);
        (await ReadAsync(await AskAsync(first))).GetProperty("status").GetString().Should().Be("requested");

        var own = await ReadAsync(await first.GetAsync(Url(string.Empty)));
        own[0].EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo(
            "id", "kind", "title", "artist", "coverUrl", "status", "have", "total", "createdAt");
        var id = own[0].GetProperty("id").GetInt64();

        (await ReadAsync(await second.GetAsync(Url(string.Empty)))).GetArrayLength().Should().Be(0);
        (await second.DeleteAsync(Url($"/{id}"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await first.DeleteAsync(Url($"/{id}"))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_caller_without_an_account_is_refused_and_so_is_a_request_page_session()
    {
        using var key = Owner();
        (await key.GetAsync(Url("/me"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await AskAsync(key)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var page = _factory.CreateClient("8.8.8.8");
        page.DefaultRequestHeaders.Add("Cookie", "WondarrRequest=anything");
        (await page.GetAsync(Url("/me"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await DatabaseAsync(database => database.Requesters.CountAsync())).Should().Be(0);
    }

    [Fact]
    public async Task While_requests_by_users_are_off_the_calls_do_not_exist()
    {
        await SettingsAsync(new RequestSettings { UsersMayRequest = false });
        using var client = User(1, "alex");

        (await client.GetAsync(Url("/me"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await AskAsync(client)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync(Url("/search?kind=7"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await DatabaseAsync(database => database.Requesters.CountAsync())).Should().Be(0);
    }

    [Fact]
    public async Task A_user_whose_access_is_off_can_neither_ask_nor_read()
    {
        using var client = User(1, "alex");
        await ReadAsync(await client.GetAsync(Url("/me")));
        await DatabaseAsync(database => database.Requesters.ExecuteUpdateAsync(set => set.SetProperty(row => row.Enabled, false)));

        (await client.GetAsync(Url("/me"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await AskAsync(client)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await DatabaseAsync(database => database.MusicRequests.CountAsync())).Should().Be(0);
    }

    [Fact]
    public async Task The_rate_limits_are_each_users_own()
    {
        using var client = User(1, "alex");
        using var other = User(2, "sam");

        for (var search = 0; search < RequestPageLimits.SearchesPerMinute; search++)
        {
            (await client.GetAsync(Url("/search?kind=song&term=x"))).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await client.GetAsync(Url("/search?kind=song&term=x"))).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await other.GetAsync(Url("/search?kind=song&term=x"))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task The_status_is_on_while_either_way_of_requesting_is(bool page, bool users, bool enabled)
    {
        await SettingsAsync(new RequestSettings { Enabled = page, UsersMayRequest = users });
        using var owner = Owner();

        var status = await owner.GetFromJsonAsync<JsonElement>(new Uri("/api/v1/request/status", UriKind.Relative));

        (status.GetProperty("enabled").GetBoolean(), status.GetProperty("usersMayRequest").GetBoolean())
            .Should().Be((enabled, users));
    }

    private static Uri Url(string rest) => new("/api/v1/myrequest" + rest, UriKind.Relative);

    private static Task<HttpResponseMessage> AskAsync(HttpClient client) =>
        client.PostAsJsonAsync(
            Url(string.Empty),
            new { kind = "song", source = "musicbrainz", id = RecordingId });

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    private HttpClient Owner()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", _factory.ApiKey);

        return client;
    }

    private HttpClient User(long account, string name)
    {
        var client = Owner();
        client.DefaultRequestHeaders.Add(AccountHeader, account.ToString(System.Globalization.CultureInfo.InvariantCulture));
        client.DefaultRequestHeaders.Add(NameHeader, name);

        return client;
    }

    private async Task<T> DatabaseAsync<T>(Func<WondarrDbContext, Task<T>> read)
    {
        await using var scope = _factory.Services.CreateAsyncScope();

        return await read(scope.ServiceProvider.GetRequiredService<WondarrDbContext>());
    }

    private async Task SettingsAsync(RequestSettings settings)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISettingsRepository>()
            .SetAsync(RequestSettingsService.SettingKey, settings, CancellationToken.None);
    }

    /// <summary>Puts the account, name and level claims on a caller who sends the headers.</summary>
    private sealed class HeaderAccount(IHttpContextAccessor http) : IClaimsTransformation
    {
        public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
        {
            var headers = http.HttpContext!.Request.Headers;

            if (!headers.TryGetValue(AccountHeader, out var account))
            {
                return Task.FromResult(principal);
            }

            var user = new ClaimsIdentity(
                [
                    new Claim(AccountClaims.AccountClaim, account.ToString()),
                    new Claim(AccountClaims.AccessClaim, nameof(AccessLevel.Read)),
                    new Claim("user", headers[NameHeader].ToString()),
                ],
                "Test",
                "user",
                "identifier");

            return Task.FromResult(new ClaimsPrincipal([user, .. principal.Identities.Where(identity => identity.AuthenticationType != "Test")]));
        }
    }
}

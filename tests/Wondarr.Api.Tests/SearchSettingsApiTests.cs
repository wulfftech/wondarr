using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Wondarr.Core.Searching;
using Xunit;

namespace Wondarr.Api.Tests;

/// <summary>
/// Not parallelised: the environment-lock test sets a real <c>APP__SEARCH__TORRENTS_BEFORE_YOUTUBE</c>
/// variable for the duration of its run, and a concurrently starting host would read it.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SearchSettingsApiTestsSeries
{
    /// <summary>The collection's name, shared by the test class.</summary>
    public const string Name = "Search settings API";
}

/// <summary><c>GET/PUT /api/v1/config/search</c>: the source-order switch on Settings &gt; Indexers.</summary>
[Collection(SearchSettingsApiTestsSeries.Name)]
public sealed class SearchSettingsApiTests
{
    private const string Endpoint = "/api/v1/config/search";
    private const string Variable = "APP__SEARCH__TORRENTS_BEFORE_YOUTUBE";

    [Fact]
    public async Task The_endpoint_needs_the_api_key()
    {
        using var factory = new WondarrAppFactory();
        using var client = factory.CreateClient();

        using var read = await client.GetAsync(new Uri(Endpoint, UriKind.Relative));
        read.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var write = await client.PutAsync(
            new Uri(Endpoint, UriKind.Relative),
            new StringContent("""{"torrentsBeforeYouTube":true}""", Encoding.UTF8, "application/json"));
        write.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_setting_is_off_by_default_round_trips_and_applies_without_a_restart()
    {
        using var factory = new WondarrAppFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", factory.ApiKey);

        var (_, read) = await SendAsync(client, HttpMethod.Get);
        read["torrentsBeforeYouTube"]!.GetValue<bool>().Should().BeFalse();
        read["torrentsBeforeYouTubeLocked"]!.GetValue<bool>().Should().BeFalse();

        var (_, unchanged) = await SendAsync(client, HttpMethod.Put, "{}");
        unchanged["torrentsBeforeYouTube"]!.GetValue<bool>().Should().BeFalse();

        var (status, put) = await SendAsync(client, HttpMethod.Put, """{"torrentsBeforeYouTube":true}""");
        status.Should().Be(HttpStatusCode.OK);
        put["torrentsBeforeYouTube"]!.GetValue<bool>().Should().BeTrue();

        (await File.ReadAllTextAsync(Path.Combine(factory.ConfigDir, "config.yml")))
            .Should().Contain("search:").And.Contain("torrents_before_youtube: true");

        var (_, again) = await SendAsync(client, HttpMethod.Get);
        again["torrentsBeforeYouTube"]!.GetValue<bool>().Should().BeTrue();

        using var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IOptionsMonitor<SearchOptions>>().CurrentValue.TorrentsBeforeYouTube
            .Should().BeTrue("the options reload, so the next search uses the new order");
    }

    [Fact]
    public async Task A_setting_the_environment_owns_is_read_only_and_a_change_is_refused_with_the_variable_named()
    {
        Environment.SetEnvironmentVariable(Variable, "true");

        try
        {
            using var factory = new WondarrAppFactory();
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Api-Key", factory.ApiKey);

            var (_, read) = await SendAsync(client, HttpMethod.Get);
            read["torrentsBeforeYouTube"]!.GetValue<bool>().Should().BeTrue();
            read["torrentsBeforeYouTubeLocked"]!.GetValue<bool>().Should().BeTrue();

            var (status, body) = await SendAsync(client, HttpMethod.Put, """{"torrentsBeforeYouTube":false}""");
            status.Should().Be(HttpStatusCode.BadRequest);
            body["errors"]!["settings"]!.AsArray()
                .Should().Contain(message => message!.GetValue<string>().Contains(Variable));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Variable, null);
        }
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body)> SendAsync(
        HttpClient client,
        HttpMethod method,
        string? json = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(Endpoint, UriKind.Relative));

        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request);

        return (response.StatusCode, (JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
    }
}

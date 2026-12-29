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
/// Not parallelised: the environment-lock tests set a real <c>APP__SEARCH__</c>
/// variable for the duration of their run, and a concurrently starting host would read it.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SearchSettingsApiTestsSeries
{
    /// <summary>The collection's name, shared by the test class.</summary>
    public const string Name = "Search settings API";
}

/// <summary><c>GET/PUT /api/v1/config/search</c>: the search switches on Settings &gt; Indexers.</summary>
[Collection(SearchSettingsApiTestsSeries.Name)]
public sealed class SearchSettingsApiTests
{
    private const string Endpoint = "/api/v1/config/search";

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

    [Theory]
    [InlineData("torrentsBeforeYouTube", "torrents_before_youtube", "bestQualityFirst")]
    [InlineData("bestQualityFirst", "best_quality_first", "torrentsBeforeYouTube")]
    public async Task Each_setting_is_off_by_default_round_trips_and_applies_without_a_restart(
        string field,
        string key,
        string other)
    {
        using var factory = new WondarrAppFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", factory.ApiKey);

        var (_, read) = await SendAsync(client, HttpMethod.Get);
        read[field]!.GetValue<bool>().Should().BeFalse();
        read[field + "Locked"]!.GetValue<bool>().Should().BeFalse();

        var (_, unchanged) = await SendAsync(client, HttpMethod.Put, "{}");
        unchanged[field]!.GetValue<bool>().Should().BeFalse();

        var (status, put) = await SendAsync(client, HttpMethod.Put, $$"""{"{{field}}":true}""");
        status.Should().Be(HttpStatusCode.OK);
        put[field]!.GetValue<bool>().Should().BeTrue();
        put[other]!.GetValue<bool>().Should().BeFalse("a field that is not sent is left alone");

        (await File.ReadAllTextAsync(Path.Combine(factory.ConfigDir, "config.yml")))
            .Should().Contain("search:").And.Contain(key + ": true");

        var (_, again) = await SendAsync(client, HttpMethod.Get);
        again[field]!.GetValue<bool>().Should().BeTrue();

        using var scope = factory.Services.CreateScope();
        var options = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<SearchOptions>>().CurrentValue;
        (field == "bestQualityFirst" ? options.BestQualityFirst : options.TorrentsBeforeYouTube)
            .Should().BeTrue("the options reload, so the next search uses the new value");
    }

    [Theory]
    [InlineData("torrentsBeforeYouTube", "APP__SEARCH__TORRENTS_BEFORE_YOUTUBE", "bestQualityFirst")]
    [InlineData("bestQualityFirst", "APP__SEARCH__BEST_QUALITY_FIRST", "torrentsBeforeYouTube")]
    public async Task A_setting_the_environment_owns_is_read_only_and_a_change_is_refused_with_the_variable_named(
        string field,
        string variable,
        string other)
    {
        Environment.SetEnvironmentVariable(variable, "true");

        try
        {
            using var factory = new WondarrAppFactory();
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Api-Key", factory.ApiKey);

            var (_, read) = await SendAsync(client, HttpMethod.Get);
            read[field]!.GetValue<bool>().Should().BeTrue();
            read[field + "Locked"]!.GetValue<bool>().Should().BeTrue();
            read[other + "Locked"]!.GetValue<bool>().Should().BeFalse();

            var (status, body) = await SendAsync(client, HttpMethod.Put, $$"""{"{{field}}":false}""");
            status.Should().Be(HttpStatusCode.BadRequest);
            body["errors"]!["settings"]!.AsArray()
                .Should().Contain(message => message!.GetValue<string>().Contains(variable));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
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

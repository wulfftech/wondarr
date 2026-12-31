using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Wondarr.Api.Authentication;

namespace Wondarr.Api.Tests;

/// <summary>What the tests about users share: making them over the API, and a browser that is signed in as one.</summary>
internal static class UserSession
{
    public const string AdminName = "admin";
    public const string Password = "correct horse battery";

    private static int _address;

    /// <summary>An instance where everyone has to sign in, with its first Admin.</summary>
    public static async Task<WondarrAppFactory> CreateFactoryAsync(Action<IServiceCollection>? services = null)
    {
        var factory = new WondarrAppFactory(TestConfiguration.Of(("Server:AuthRequired", "Enabled")), services);
        using var key = factory.WithKey();
        using var made = await key.PutAsJsonAsync(Uri("/api/v1/auth/user"), new { username = AdminName, password = Password });
        made.StatusCode.Should().Be(HttpStatusCode.NoContent);

        return factory;
    }

    public static HttpClient WithKey(this WondarrAppFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", factory.ApiKey);

        return client;
    }

    /// <summary>A browser with the web app open, on an address of its own because sign-ins are counted per address.</summary>
    public static HttpClient Browser(this WondarrAppFactory factory)
    {
        var number = Interlocked.Increment(ref _address);
        var client = factory.CreateClient($"8.8.{number / 250}.{(number % 250) + 1}");
        client.DefaultRequestHeaders.Add(WebSessionAuthenticationHandler.HeaderName, factory.Services.GetRequiredService<WebClientTokens>().Create());

        return client;
    }

    public static async Task<long> AddUserAsync(this WondarrAppFactory factory, string name, string access, string? password = Password)
    {
        using var key = factory.WithKey();
        using var response = await key.PostAsJsonAsync(Uri("/api/v1/user"), new { username = name, access, password });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("user").GetProperty("id").GetInt64();
    }

    public static async Task<HttpClient> SignedInAsync(this WondarrAppFactory factory, string name, string password = Password)
    {
        var browser = factory.Browser();
        (await browser.LoginAsync(name, password)).Should().Be("/");

        return browser;
    }

    /// <summary>Where a sign-in ends up.</summary>
    public static async Task<string> LoginAsync(this HttpClient browser, string name, string password)
    {
        using var response = await browser.PostAsync(Uri("/login"), new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = name,
            ["password"] = password,
        }));
        response.StatusCode.Should().Be(HttpStatusCode.Found);

        return response.Headers.Location!.ToString();
    }

    public static async Task<HttpStatusCode> StatusAsync(this HttpClient client, string path)
    {
        using var response = await client.GetAsync(Uri(path));

        return response.StatusCode;
    }

    /// <summary>The user in <c>/initialize.json</c>, and whether the key came along.</summary>
    public static async Task<string> WhoAsync(this HttpClient client)
    {
        var page = await client.GetFromJsonAsync<JsonElement>(Uri("/initialize.json"));
        var user = page.GetProperty("user");
        var key = page.GetProperty("apiKey").ValueKind == JsonValueKind.Null ? "no key" : "key";

        return $"{user.GetProperty("name").GetString()} {user.GetProperty("access").GetString()} {user.GetProperty("source").GetString()} {key}";
    }

    public static Uri Uri(string path) => new(path, UriKind.Relative);
}

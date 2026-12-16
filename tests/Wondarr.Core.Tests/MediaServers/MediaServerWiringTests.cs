using Wondarr.Core.HealthCheck;
using Wondarr.Core.Importing;
using Wondarr.Core.Logging;
using Wondarr.Core.MediaServers;
using Wondarr.Core.Messaging;
using Wondarr.Core.Persistence;
using Wondarr.Core.Plex;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Wondarr.Core.Tests.MediaServers;

public class LibraryScanNotifierTests
{
    [Fact]
    public void A_request_reaches_Plex_and_the_media_servers()
    {
        var plex = Substitute.For<IPlexLibraryUpdater>();
        var media = Substitute.For<IMediaServerUpdater>();

        new LibraryScanNotifier(plex, media, NullLogger<LibraryScanNotifier>.Instance).RequestFolder(7, "/music/A");

        plex.Received(1).RequestFolder(7, "/music/A");
        media.Received(1).RequestFolder(7, "/music/A");
    }

    [Fact]
    public void Plex_throwing_does_not_stop_the_media_servers_and_the_caller_never_sees_it()
    {
        var plex = Substitute.For<IPlexLibraryUpdater>();
        var media = Substitute.For<IMediaServerUpdater>();
        plex.When(updater => updater.RequestFolder(Arg.Any<long>(), Arg.Any<string>()))
            .Do(_ => throw new InvalidOperationException("plex broke"));

        var act = () => new LibraryScanNotifier(plex, media, NullLogger<LibraryScanNotifier>.Instance).RequestFolder(7, "/music/A");

        act.Should().NotThrow();
        media.Received(1).RequestFolder(7, "/music/A");
    }

    [Fact]
    public void The_media_servers_throwing_does_not_stop_Plex()
    {
        var plex = Substitute.For<IPlexLibraryUpdater>();
        var media = Substitute.For<IMediaServerUpdater>();
        media.When(updater => updater.RequestFolder(Arg.Any<long>(), Arg.Any<string>()))
            .Do(_ => throw new InvalidOperationException("media broke"));

        var act = () => new LibraryScanNotifier(plex, media, NullLogger<LibraryScanNotifier>.Instance).RequestFolder(7, "/music/A");

        act.Should().NotThrow();
        plex.Received(1).RequestFolder(7, "/music/A");
    }
}

public class MediaServerServiceCollectionTests
{
    [Fact]
    public void Asking_for_the_notifier_gives_the_fan_out_never_just_Plex()
    {
        using var provider = BuildProvider();

        var notifier = provider.GetRequiredService<ILibraryScanNotifier>();

        notifier.Should().BeOfType<LibraryScanNotifier>();
        notifier.Should().NotBeSameAs(provider.GetRequiredService<IPlexLibraryUpdater>());
        provider.GetRequiredService<ILibraryScanNotifier>().Should().BeSameAs(notifier, "one fan-out for the app");
    }

    [Fact]
    public void Plex_and_the_media_server_updater_are_each_one_shared_instance_that_handles_imports_and_runs_hosted()
    {
        using var provider = BuildProvider();

        provider.GetRequiredService<IPlexLibraryUpdater>().Should().BeSameAs(provider.GetRequiredService<PlexLibraryUpdater>());
        provider.GetRequiredService<IMediaServerUpdater>().Should().BeSameAs(provider.GetRequiredService<MediaServerUpdater>());

        var handlers = provider.GetServices<IHandle<SongImportedEvent>>().ToList();
        handlers.Should().ContainSingle(handler => handler is MediaServerUpdater);
        handlers.Should().ContainSingle(handler => handler is PlexLibraryUpdater);

        provider.GetServices<IHostedService>().Should().ContainSingle(service => service is MediaServerUpdater)
            .Which.Should().BeSameAs(provider.GetRequiredService<MediaServerUpdater>());
    }

    [Fact]
    public void The_callers_that_take_the_notifier_get_the_fan_out()
    {
        using var provider = BuildProvider();

        // Resolved the way a caller is built: by its constructor parameter type.
        var notifier = ActivatorUtilities.CreateInstance<Holder>(provider).Notifier;

        notifier.Should().BeOfType<LibraryScanNotifier>();
    }

    [Fact]
    public void The_named_clients_have_a_fifteen_second_timeout_and_never_follow_a_redirect()
    {
        using var provider = BuildProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var handlers = provider.GetRequiredService<IHttpMessageHandlerFactory>();

        foreach (var name in new[] { JellyfinClient.ClientName, NavidromeClient.ClientName, AutopulseClient.ClientName })
        {
            factory.CreateClient(name).Timeout.Should().Be(TimeSpan.FromSeconds(15));

            HttpMessageHandler? handler = handlers.CreateHandler(name);

            while (handler is DelegatingHandler delegating)
            {
                // No retry or resilience handler in front of the primary one.
                delegating.GetType().Name.Should().NotContain("Resilience").And.NotContain("Retry");
                handler = delegating.InnerHandler;
            }

            handler.Should().BeOfType<SocketsHttpHandler>().Which.AllowAutoRedirect.Should().BeFalse();
        }
    }

    [Fact]
    public void The_clients_and_the_connection_service_are_wired()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IJellyfinClient>().Should().BeOfType<JellyfinClient>();
        scope.ServiceProvider.GetRequiredService<INavidromeClient>().Should().BeOfType<NavidromeClient>();
        scope.ServiceProvider.GetRequiredService<IAutopulseClient>().Should().BeOfType<AutopulseClient>();
        scope.ServiceProvider.GetRequiredService<IMediaServerConnectionService>().Should().BeOfType<MediaServerConnectionService>();
    }

    [Fact]
    public void There_is_one_health_check_per_server()
    {
        using var provider = BuildProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetServices<IHealthCheck>()
            .OfType<MediaServerHealthCheck>()
            .Select(check => check.Name)
            .Should().BeEquivalentTo("JellyfinHealthCheck", "NavidromeHealthCheck", "AutopulseHealthCheck");
    }

    private static ServiceProvider BuildProvider()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddSingleton<ISecretRegistry, SecretRegistry>();
        services.AddScoped(_ => Substitute.For<ISettingsRepository>());
        services.AddDbContext<WondarrDbContext>(options => options.UseSqlite("Data Source=:memory:").UseSnakeCaseNamingConvention());
        services.AddWondarrPlex(configuration);
        services.AddWondarrMediaServers(configuration);

        return services.BuildServiceProvider();
    }

    private sealed class Holder(ILibraryScanNotifier notifier)
    {
        public ILibraryScanNotifier Notifier { get; } = notifier;
    }
}

public class MediaServerHealthCheckTests
{
    private readonly IMediaServerUpdater _updater = Substitute.For<IMediaServerUpdater>();
    private readonly IMediaServerConnectionService _connection = Substitute.For<IMediaServerConnectionService>();

    [Theory]
    [InlineData(MediaServerKind.Jellyfin)]
    [InlineData(MediaServerKind.Navidrome)]
    [InlineData(MediaServerKind.Autopulse)]
    public async Task Without_a_failure_it_is_healthy(MediaServerKind kind)
    {
        _updater.GetLastError(kind).Returns((string?)null);

        var result = await new MediaServerHealthCheck(kind, _updater, _connection).CheckAsync(CancellationToken.None);

        result.Type.Should().Be(HealthCheckResult.Ok);
        result.Source.Should().Be($"{kind}HealthCheck");
    }

    [Theory]
    [InlineData(MediaServerKind.Jellyfin)]
    [InlineData(MediaServerKind.Navidrome)]
    [InlineData(MediaServerKind.Autopulse)]
    public async Task A_failure_with_no_server_connected_is_healthy(MediaServerKind kind)
    {
        _updater.GetLastError(kind).Returns("not answering");
        _connection.GetJellyfinContextAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<JellyfinContext?>(null));
        _connection.GetNavidromeContextAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<NavidromeCredentials?>(null));
        _connection.GetAutopulseContextAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<AutopulseContext?>(null));

        var result = await new MediaServerHealthCheck(kind, _updater, _connection).CheckAsync(CancellationToken.None);

        result.Type.Should().Be(HealthCheckResult.Ok);
    }

    [Fact]
    public async Task A_Jellyfin_failure_is_a_warning_for_Jellyfin_only()
    {
        _updater.GetLastError(MediaServerKind.Jellyfin).Returns("The Jellyfin server could not be reached: refused");
        _updater.GetLastError(MediaServerKind.Navidrome).Returns((string?)null);
        _connection.GetJellyfinContextAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<JellyfinContext?>(
            new JellyfinContext(new Uri("http://jf:8096"), "jf-key-0123456789", new Dictionary<long, string>())));

        var jellyfin = await new MediaServerHealthCheck(MediaServerKind.Jellyfin, _updater, _connection).CheckAsync(CancellationToken.None);
        var navidrome = await new MediaServerHealthCheck(MediaServerKind.Navidrome, _updater, _connection).CheckAsync(CancellationToken.None);

        jellyfin.Type.Should().Be(HealthCheckResult.Warning);
        jellyfin.Message.Should().Be("Jellyfin scan request failed: The Jellyfin server could not be reached: refused");
        jellyfin.Message.Should().NotContain("jf-key-0123456789");
        navidrome.Type.Should().Be(HealthCheckResult.Ok);
    }

    [Fact]
    public async Task An_autopulse_failure_with_autopulse_connected_is_a_warning_without_the_password()
    {
        _updater.GetLastError(MediaServerKind.Autopulse).Returns("autopulse has no trigger named wondarr");
        _connection.GetAutopulseContextAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<AutopulseContext?>(
            new AutopulseContext(
                new AutopulseConnection(new Uri("http://ap:2875"), "admin", "ap-pass-0123456789", "wondarr"),
                new Dictionary<long, string>())));

        var result = await new MediaServerHealthCheck(MediaServerKind.Autopulse, _updater, _connection).CheckAsync(CancellationToken.None);

        result.Type.Should().Be(HealthCheckResult.Warning);
        result.Message.Should().Be("Autopulse scan request failed: autopulse has no trigger named wondarr");
        result.Message.Should().NotContain("ap-pass-0123456789");
    }

    [Fact]
    public async Task A_Navidrome_failure_with_a_server_connected_is_a_warning()
    {
        _updater.GetLastError(MediaServerKind.Navidrome).Returns("Navidrome was still scanning after 30 minutes");
        _connection.GetNavidromeContextAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<NavidromeCredentials?>(
            new NavidromeCredentials(new Uri("http://nd:4533"), "wondarr", "nd-pass-0123456789")));

        var result = await new MediaServerHealthCheck(MediaServerKind.Navidrome, _updater, _connection).CheckAsync(CancellationToken.None);

        result.Type.Should().Be(HealthCheckResult.Warning);
        result.Message.Should().Contain("still scanning").And.NotContain("nd-pass-0123456789");
    }
}

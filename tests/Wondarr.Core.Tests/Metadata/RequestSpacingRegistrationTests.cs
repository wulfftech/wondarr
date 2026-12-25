using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Wondarr.Core.Logging;
using Wondarr.Core.Metadata;
using Wondarr.Core.Metadata.Http;
using Xunit;

namespace Wondarr.Core.Tests.Metadata;

/// <summary>A request refused for a provider's cooldown says which provider it was.</summary>
public sealed class RequestSpacingRegistrationTests
{
    [Theory]
    [InlineData("musicbrainz", "IMusicBrainzClient")]
    [InlineData("acoustid", "IAcoustIdClient")]
    [InlineData("coverartarchive", "ICoverArtArchiveClient")]
    [InlineData("deezer", "IDeezerClient")]
    [InlineData("itunes", "IITunesClient")]
    [InlineData("lastfm", "lastfm")]
    [InlineData("listenbrainz-labs", "IListenBrainzLabsClient")]
    [InlineData("lrclib", "ILrclibClient")]
    public async Task A_cooldown_error_names_the_provider(string provider, string clientName)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISecretRegistry, SecretRegistry>();
        services.AddWondarrMetadata(new ConfigurationBuilder().Build());
        services.Configure<MetadataOptions>(options => options.RetryBaseDelay = TimeSpan.FromMilliseconds(1));
        await using var container = services.BuildServiceProvider();

        // Each gate is registered under its provider's name.
        var gate = container.GetRequiredKeyedService<RequestSpacingGate>(provider);
        gate.DelayUntil(gate.UtcNow.AddMinutes(2));
        using var client = container.GetRequiredService<IHttpClientFactory>().CreateClient(clientName);

        using var interactive = InteractiveRequests.Begin();
        var send = () => client.GetAsync(new Uri("http://provider.test/"));

        (await send.Should().ThrowAsync<MetadataProviderException>()).Which.Provider.Should().Be(provider);
    }
}

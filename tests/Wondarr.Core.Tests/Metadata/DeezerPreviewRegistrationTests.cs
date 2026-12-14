using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Wondarr.Core.Media;
using Wondarr.Core.Metadata.Deezer;
using Xunit;

namespace Wondarr.Core.Tests.Metadata;

/// <summary>How the Deezer preview check is wired: the option, the source and its download client (M-93).</summary>
public sealed class DeezerPreviewRegistrationTests
{
    [Fact]
    public void Binds_the_option_resolves_the_source_and_follows_a_reload()
    {
        var configuration = new ConfigurationManager();
        configuration["DeezerPreview:Enabled"] = "false";

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<IDeezerClient>());
        services.AddSingleton(Substitute.For<IFingerprinter>());
        services.AddWondarrDeezerPreviews(configuration);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptionsMonitor<DeezerPreviewOptions>>();

        options.CurrentValue.Enabled.Should().BeFalse();
        provider.GetRequiredService<IDeezerPreviewSource>().Should().NotBeNull();

        var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(DeezerPreviewSource.HttpClientName);

        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }

        handler.Should().BeOfType<HttpClientHandler>().Which.AllowAutoRedirect.Should().BeFalse();

        configuration["DeezerPreview:Enabled"] = "true";
        ((IConfigurationRoot)configuration).Reload();

        options.CurrentValue.Enabled.Should().BeTrue();
    }

    [Fact]
    public void Is_on_without_any_configuration()
    {
        var services = new ServiceCollection();
        services.AddWondarrDeezerPreviews(new ConfigurationBuilder().Build());

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<DeezerPreviewOptions>>().Value.Enabled.Should().BeTrue();
    }
}

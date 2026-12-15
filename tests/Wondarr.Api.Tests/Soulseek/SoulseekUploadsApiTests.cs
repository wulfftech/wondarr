using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Wondarr.Api.Soulseek;
using Wondarr.Sources.Slskd;
using Xunit;

namespace Wondarr.Api.Tests.Soulseek;

/// <summary>The Soulseek uploads endpoints, against a real host with a stand-in for slskd's transfer API.</summary>
public sealed class SoulseekUploadsApiTests : IDisposable
{
    private const string UploadsEndpoint = "/api/v1/soulseek/uploads";
    private static readonly DateTime Base = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly ISlskdTransferApi _slskd = Substitute.For<ISlskdTransferApi>();
    private readonly WondarrAppFactory _factory;

    public SoulseekUploadsApiTests()
    {
        _factory = new WondarrAppFactory(configureServices: services =>
        {
            services.RemoveAll<ISlskdTransferApi>();
            services.AddSingleton(_slskd);
        });
    }

    [Fact]
    public async Task Lists_active_uploads_in_progress_first_and_finished_newest_first()
    {
        _slskd.ListUploadsAsync(Arg.Any<CancellationToken>()).Returns([
            Group(
                "alice",
                Transfer("Music\\Rock\\Album\\queued-old.flac", "Queued, Remotely", requested: 1),
                Transfer("Music\\Rock\\Album\\going.flac", "InProgress", requested: 5, percent: 42, speed: 2048),
                Transfer("Music\\Rock\\Album\\done-old.flac", "Completed, Succeeded", requested: 2, ended: 10),
                Transfer("Music\\Rock\\Album\\done-new.flac", "Completed, Succeeded", requested: 3, ended: 20),
                Transfer("Music\\Rock\\Album\\cut.flac", "Completed, Cancelled", requested: 3, ended: 15),
                Transfer("Music\\Rock\\Album\\bad.flac", "Completed, Errored", requested: 3, ended: 12, error: "boom")),
            Group("bob", Transfer("Music\\queued-new.flac", "Queued, Locally", requested: 4)),
        ]);

        using var client = Client();
        using var document = await GetAsync(client);

        var active = document.RootElement.GetProperty("active").EnumerateArray().ToList();
        active.Select(item => item.GetProperty("file").GetString())
            .Should().Equal("going.flac", "queued-old.flac", "queued-new.flac");
        active[0].GetProperty("state").GetString().Should().Be("inProgress");
        active[0].GetProperty("percentComplete").GetDouble().Should().Be(42);
        active[0].GetProperty("averageSpeed").GetDouble().Should().Be(2048);
        active[0].GetProperty("folder").GetString().Should().Be("Album");
        active[1].GetProperty("state").GetString().Should().Be("queued");
        active[1].GetProperty("username").GetString().Should().Be("alice");

        var finished = document.RootElement.GetProperty("finished").EnumerateArray().ToList();
        finished.Select(item => item.GetProperty("file").GetString())
            .Should().Equal("done-new.flac", "cut.flac", "bad.flac", "done-old.flac");
        finished.Select(item => item.GetProperty("state").GetString())
            .Should().Equal("succeeded", "cancelled", "failed", "succeeded");
        finished[2].GetProperty("error").GetString().Should().Be("boom");
    }

    [Theory]
    [InlineData("Completed, Succeeded", "succeeded")]
    [InlineData("Completed, Cancelled", "cancelled")]
    [InlineData("Completed, Errored", "failed")]
    [InlineData("Completed, Rejected", "failed")]
    [InlineData("Completed, TimedOut", "failed")]
    [InlineData("Completed, Aborted", "failed")]
    [InlineData("Completed", "failed")]
    [InlineData("Queued, Remotely", "queued")]
    [InlineData("Requested", "queued")]
    [InlineData("Initializing", "inProgress")]
    [InlineData("InProgress", "inProgress")]
    public void Maps_slskd_states(string slskdState, string expected) =>
        SoulseekUploadMapper.MapState(slskdState).Should().Be(expected);

    [Fact]
    public void Splits_remote_paths_on_backslashes()
    {
        SoulseekUploadMapper.LastSegment("@@Share\\Music\\Album\\01 Song.mp3").Should().Be("01 Song.mp3");
        SoulseekUploadMapper.ParentSegment("@@Share\\Music\\Album\\01 Song.mp3").Should().Be("Album");
        SoulseekUploadMapper.ParentSegment("lonely.mp3").Should().BeEmpty();
        SoulseekUploadMapper.LastSegment(string.Empty).Should().BeEmpty();
    }

    [Fact]
    public async Task Caps_finished_uploads_at_two_hundred_keeping_the_newest()
    {
        var files = Enumerable.Range(0, 250)
            .Select(index => Transfer($"Music\\f{index}.flac", "Completed, Succeeded", requested: 0, ended: index))
            .ToArray();
        _slskd.ListUploadsAsync(Arg.Any<CancellationToken>()).Returns([Group("alice", files)]);

        using var client = Client();
        using var document = await GetAsync(client);

        var finished = document.RootElement.GetProperty("finished").EnumerateArray().ToList();
        finished.Should().HaveCount(200);
        finished[0].GetProperty("file").GetString().Should().Be("f249.flac");
        finished[^1].GetProperty("file").GetString().Should().Be("f50.flac");
    }

    [Fact]
    public async Task Answers_503_when_slskd_does_not_answer()
    {
        _slskd.ListUploadsAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new HttpRequestException("refused"));

        using var client = Client();
        using var response = await client.GetAsync(new Uri(UploadsEndpoint, UriKind.Relative));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Soulseek is not running");
    }

    [Fact]
    public async Task Cancels_an_upload_and_answers_204()
    {
        var id = Guid.NewGuid();

        using var client = Client();
        using var response = await client.DeleteAsync(new Uri($"{UploadsEndpoint}/alice/{id:D}", UriKind.Relative));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await _slskd.Received(1).CancelUploadAsync("alice", id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Answers_204_for_an_upload_slskd_no_longer_has()
    {
        // The transfer API treats slskd's 404 as done, so the call returns normally.
        _slskd.CancelUploadAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        using var client = Client();
        using var response = await client.DeleteAsync(new Uri($"{UploadsEndpoint}/alice/{Guid.NewGuid():D}", UriKind.Relative));

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Cancelling_answers_503_when_slskd_does_not_answer()
    {
        _slskd.CancelUploadAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("refused"));

        using var client = Client();
        using var response = await client.DeleteAsync(new Uri($"{UploadsEndpoint}/alice/{Guid.NewGuid():D}", UriKind.Relative));

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task The_uploads_endpoints_require_an_api_key()
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync(new Uri(UploadsEndpoint, UriKind.Relative));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    public void Dispose() => _factory.Dispose();

    private static SlskdUserTransfers Group(string username, params SlskdTransfer[] files) => new()
    {
        Username = username,
        Directories = [new SlskdTransferDirectory { Directory = "x", FileCount = files.Length, Files = files }],
    };

    private static SlskdTransfer Transfer(
        string filename,
        string state,
        int requested,
        int? ended = null,
        double percent = 0,
        double speed = 0,
        string? error = null) => new()
    {
        Id = Guid.NewGuid(),
        Username = string.Empty,
        Direction = "Upload",
        Filename = filename,
        Size = 1000,
        State = state,
        PercentComplete = percent,
        AverageSpeed = speed,
        Exception = error,
        RequestedAt = Base.AddMinutes(requested),
        EndedAt = ended is null ? null : Base.AddMinutes(ended.Value),
    };

    private HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", _factory.ApiKey);

        return client;
    }

    private static async Task<JsonDocument> GetAsync(HttpClient client)
    {
        using var response = await client.GetAsync(new Uri(UploadsEndpoint, UriKind.Relative));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
}

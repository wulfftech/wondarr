using System.Net;
using System.Text;
using Wondarr.Core.Logging;
using Wondarr.Core.MediaServers;
using Wondarr.Core.Persistence;
using Wondarr.Core.Tests.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Wondarr.Core.Tests.MediaServers;

/// <summary>A request as the server would have seen it, body included (the client disposes its own copy).</summary>
internal sealed record RecordedRequest(
    HttpMethod Method,
    Uri Uri,
    string? Authorization,
    string? ContentType,
    string Body,
    IReadOnlyDictionary<string, string> Headers);

/// <summary>Serves one scripted answer per request and records what it was asked, with the body read.</summary>
internal sealed class RecordingHandler : HttpMessageHandler
{
    private readonly Func<RecordedRequest, HttpResponseMessage> _responder;

    public RecordingHandler(Func<RecordedRequest, HttpResponseMessage> responder) => _responder = responder;

    public List<RecordedRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken);

        var recorded = new RecordedRequest(
            request.Method,
            request.RequestUri!,
            request.Headers.TryGetValues("Authorization", out var values) ? string.Join(",", values) : null,
            request.Content?.Headers.ContentType?.MediaType,
            body,
            request.Headers.ToDictionary(header => header.Key, header => string.Join(",", header.Value)));

        Requests.Add(recorded);

        return _responder(recorded);
    }
}

/// <summary>Content with no known length, as a chunked response has.</summary>
internal sealed class UnknownLengthContent : HttpContent
{
    private readonly byte[] _bytes;

    public UnknownLengthContent(string text) => _bytes = Encoding.UTF8.GetBytes(text);

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        stream.WriteAsync(_bytes, 0, _bytes.Length);

    protected override bool TryComputeLength(out long length)
    {
        length = -1;

        return false;
    }
}

/// <summary>A body that sends a few bytes and then stalls until cancelled, as a server dripping its answer does.</summary>
internal sealed class StalledBodyHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StalledStream()),
        });

    private sealed class StalledStream : Stream
    {
        private bool _sent;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent)
            {
                _sent = true;
                buffer.Span[0] = (byte)'{';

                return 1;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>The hand-written answers under tests/fixtures/jellyfin and tests/fixtures/navidrome.</summary>
internal static class MediaServerFixtures
{
    public static string Read(string server, string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", server, name));

    public static HttpResponseMessage Json(string server, string fixture, HttpStatusCode status = HttpStatusCode.OK) =>
        Body(Read(server, fixture), status);

    public static HttpResponseMessage Body(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Empty(HttpStatusCode status = HttpStatusCode.OK) => new(status);
}

/// <summary>A settings-backed connection service over a real database and substituted clients.</summary>
internal sealed class MediaServerHarness : IDisposable
{
    private readonly List<WondarrDbContext> _contexts = [];

    public MediaServerHarness()
    {
        Database = new SqliteTestDatabase();
        Database.MigrateAsync(Time).GetAwaiter().GetResult();
    }

    public SqliteTestDatabase Database { get; }

    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));

    public IJellyfinClient Jellyfin { get; } = Substitute.For<IJellyfinClient>();

    public INavidromeClient Navidrome { get; } = Substitute.For<INavidromeClient>();

    public IAutopulseClient Autopulse { get; } = Substitute.For<IAutopulseClient>();

    public SecretRegistry Secrets { get; } = new();

    public MediaServerConnectionService CreateService() =>
        new(
            NewRepository(),
            NewContext(),
            Jellyfin,
            Navidrome,
            Autopulse,
            Secrets,
            NullLogger<MediaServerConnectionService>.Instance);

    public Task<MediaServerSettings?> ReadSettingsAsync() =>
        NewRepository().GetAsync<MediaServerSettings>(MediaServerConnectionService.SettingKey, CancellationToken.None);

    public async Task<string?> ReadRawSettingsAsync()
    {
        var rows = await Database.ReadStringsAsync(
            $"select value from setting where \"key\" = '{MediaServerConnectionService.SettingKey}'");

        return rows.SingleOrDefault();
    }

    public async Task<long> SeedLibraryAsync(string name, string root)
    {
        await using var context = Database.CreateContext(Time);

        var library = new Wondarr.Core.Domain.Library
        {
            Name = $"{name} {Guid.NewGuid():N}",
            RootPath = root,
            NamingTemplate = "{Album Artist Name}/{Album Title}/{track:00} - {Track Title}",
        };

        context.Libraries.Add(library);
        await context.SaveChangesAsync();

        return library.Id;
    }

    public async Task RemoveLibraryAsync(long id)
    {
        await using var context = Database.CreateContext(Time);

        context.Libraries.Remove(await context.Libraries.FindAsync(id) ?? throw new InvalidOperationException());
        await context.SaveChangesAsync();
    }

    public void Dispose()
    {
        foreach (var context in _contexts)
        {
            context.Dispose();
        }

        Database.Dispose();
    }

    private WondarrDbContext NewContext()
    {
        var context = Database.CreateContext(Time);
        _contexts.Add(context);

        return context;
    }

    private SettingsRepository NewRepository() => new(NewContext());
}

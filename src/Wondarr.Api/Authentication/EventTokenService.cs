using System.Security.Cryptography;

namespace Wondarr.Api.Authentication;

/// <summary>
/// Mints and checks the tokens the web UI opens the event stream with. A browser cannot send a header on a
/// WebSocket handshake, so the page asks for a token over its session and passes that instead. It opens the
/// event stream and nothing else; a stream opened with it is closed when it ends, and the page then asks for
/// a new one, which it only gets while its session is still good. The key is random and made at start-up.
/// </summary>
public sealed class EventTokenService
{
    /// <summary>How long a token, and a stream opened with it, lasts.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    /// <summary>The same for a session that can be taken away by taking a person off a list.</summary>
    public static readonly TimeSpan GuestLifetime = TimeSpan.FromMinutes(15);

    private const string Subject = "events";

    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly TimeProvider _time;

    /// <summary>Initialises a new instance of the <see cref="EventTokenService"/> class.</summary>
    /// <param name="time">The clock.</param>
    public EventTokenService(TimeProvider time) => _time = time;

    /// <summary>Mints a token.</summary>
    /// <param name="lifetime">How long it lasts.</param>
    public string Mint(TimeSpan lifetime) => ExpiringToken.Create(_key, Subject, _time.GetUtcNow().Add(lifetime));

    /// <summary>When <paramref name="token"/> ends, or <see langword="null"/> when it is not a valid token.</summary>
    /// <param name="token">What the caller sent.</param>
    public DateTimeOffset? Validate(string? token) => ExpiringToken.Validate(_key, Subject, token, _time.GetUtcNow());
}

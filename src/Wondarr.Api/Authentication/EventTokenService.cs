using System.Security.Cryptography;
using Wondarr.Core.Domain;

namespace Wondarr.Api.Authentication;

/// <summary>
/// Mints and checks the tokens the web UI opens the event stream with. A browser cannot send a header on a
/// WebSocket handshake, so the page asks for a token over its session and passes that instead. It opens the
/// event stream and nothing else; a stream opened with it is closed when it ends, and the page then asks for
/// a new one, which it only gets while its session is still good. The key is random and made at start-up.
/// </summary>
public sealed class EventTokenService
{
    /// <summary>How long a token, and a stream opened with it, lasts for a caller without an account.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    /// <summary>The same for a user, whose level or access can be taken away while the stream is open.</summary>
    public static readonly TimeSpan UserLifetime = TimeSpan.FromMinutes(15);

    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly TimeProvider _time;

    /// <summary>Initialises a new instance of the <see cref="EventTokenService"/> class.</summary>
    /// <param name="time">The clock.</param>
    public EventTokenService(TimeProvider time) => _time = time;

    /// <summary>Mints a token.</summary>
    /// <param name="access">The level of whoever asked, which decides what the stream carries.</param>
    /// <param name="lifetime">How long it lasts.</param>
    public string Mint(AccessLevel access, TimeSpan lifetime) =>
        ExpiringToken.Create(_key, SubjectOf(access), _time.GetUtcNow().Add(lifetime));

    /// <summary>What <paramref name="token"/> is good for, or <see langword="null"/> when it is not a valid token.</summary>
    /// <param name="token">What the caller sent.</param>
    public (DateTimeOffset Ends, AccessLevel Access)? Validate(string? token)
    {
        foreach (var access in Enum.GetValues<AccessLevel>())
        {
            if (ExpiringToken.Validate(_key, SubjectOf(access), token, _time.GetUtcNow()) is { } ends)
            {
                return (ends, access);
            }
        }

        return null;
    }

    private static string SubjectOf(AccessLevel access) => $"events {access}";
}

using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace Wondarr.Api.Authentication;

/// <summary>
/// The token <c>/initialize.json</c> gives the web UI, which sends it back with every API request. It proves
/// the page got in by the front door. Without it, a reverse proxy that signs people in but lets <c>/api</c>
/// through for other tools, a common set-up because those send the API key, would leave the API open.
/// Signed with the key ring in <c>/config/asp</c>, so an open page survives a restart.
/// </summary>
public sealed class WebClientTokens
{
    /// <summary>How long a token lasts. The page asks for a new one when it is refused.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    private const string Payload = "web";

    private readonly ITimeLimitedDataProtector _protector;

    /// <summary>Initialises a new instance of the <see cref="WebClientTokens"/> class.</summary>
    /// <param name="protection">The key ring.</param>
    public WebClientTokens(IDataProtectionProvider protection)
    {
        ArgumentNullException.ThrowIfNull(protection);

        _protector = protection.CreateProtector("Wondarr.WebClient").ToTimeLimitedDataProtector();
    }

    /// <summary>Makes a token. Only for a caller that has passed the <c>UI</c> policy.</summary>
    public string Create() => _protector.Protect(Payload, Lifetime);

    /// <summary>Whether <paramref name="token"/> was made here and has not ended.</summary>
    /// <param name="token">What the caller sent.</param>
    public bool IsValid(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return false;
        }

        try
        {
            return string.Equals(_protector.Unprotect(token), Payload, StringComparison.Ordinal);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}

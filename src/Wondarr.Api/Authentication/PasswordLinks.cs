using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Wondarr.Core.Configuration;
using Wondarr.Core.Domain;

namespace Wondarr.Api.Authentication;

/// <summary>
/// Makes and reads the links with which somebody chooses their own password. A link holds the user, their stamp and
/// when it ends, encrypted with the key ring in <c>/config/asp</c>; nothing is stored. A new password makes a new
/// stamp, so a link works once, and disabling the user ends it too.
/// </summary>
public sealed class PasswordLinks
{
    /// <summary>How long a link lasts.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    private readonly IDataProtector _protector;
    private readonly IOptionsMonitor<ServerOptions> _serverOptions;
    private readonly TimeProvider _time;

    /// <summary>Initialises a new instance of the <see cref="PasswordLinks"/> class.</summary>
    /// <param name="protection">The key ring.</param>
    /// <param name="serverOptions">Holds the URL base.</param>
    /// <param name="time">The clock.</param>
    public PasswordLinks(IDataProtectionProvider protection, IOptionsMonitor<ServerOptions> serverOptions, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(protection);

        _protector = protection.CreateProtector("Wondarr.PasswordLink");
        _serverOptions = serverOptions;
        _time = time;
    }

    /// <summary>Makes a link for a user, who needs a username to sign in with afterwards.</summary>
    /// <param name="account">The user.</param>
    public PasswordLinkResource Create(Account account)
    {
        ArgumentNullException.ThrowIfNull(account);

        var ends = _time.GetUtcNow().Add(Lifetime);
        var token = _protector.Protect(string.Create(CultureInfo.InvariantCulture, $"{account.Id} {ends.ToUnixTimeSeconds()} {account.SessionStamp}"));

        return new PasswordLinkResource($"{_serverOptions.CurrentValue.UrlBase}/login/password?token={Uri.EscapeDataString(token)}", ends);
    }

    /// <summary>
    /// Reads a link back, or gives <see langword="null"/> when it was not made here or has ended. The stamp still has
    /// to be compared with the user's.
    /// </summary>
    /// <param name="token">The token in the link.</param>
    public (long Id, string Stamp)? Read(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        try
        {
            var parts = _protector.Unprotect(token).Split(' ');

            return long.Parse(parts[1], CultureInfo.InvariantCulture) > _time.GetUtcNow().ToUnixTimeSeconds()
                ? (long.Parse(parts[0], CultureInfo.InvariantCulture), parts[2])
                : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}

/// <summary>A link to choose a password with. It works once.</summary>
/// <param name="Url">The path, with the URL base. Whoever has it can sign in as the user, so it is shown once.</param>
/// <param name="ExpiresAt">When it ends.</param>
public sealed record PasswordLinkResource(string Url, DateTimeOffset ExpiresAt);

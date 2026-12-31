using Wondarr.ActiveDirectory;
using Wondarr.Core.Domain;

namespace Wondarr.Api.Authentication.DomainSignIn;

/// <summary>Sign-in with an account of a Windows or Samba domain (ADR-0016), one row of the <c>setting</c> table.</summary>
public sealed record DomainSignInSettings
{
    /// <summary>The domain's DNS name, or <see langword="null"/> while Wondarr is not connected to one.</summary>
    public string? Domain { get; init; }

    /// <summary>The one domain controller to use, or <see langword="null"/> to find them through DNS.</summary>
    public string? Controller { get; init; }

    /// <summary>The name of Wondarr's own account.</summary>
    public string AccountName { get; init; } = string.Empty;

    /// <summary>Its password, encrypted with the key ring in <c>/config/asp</c>.</summary>
    public string? ProtectedPassword { get; init; }

    /// <summary>Whether that is still the password from the command, which somebody has seen.</summary>
    public bool PasswordFromCommand { get; init; }

    /// <summary>The domain's identifier.</summary>
    public string DomainSid { get; init; } = string.Empty;

    /// <summary>The name in front of the backslash.</summary>
    public string ShortDomainName { get; init; } = string.Empty;

    /// <summary>The web addresses registered for Windows sign-in, host names only.</summary>
    public IReadOnlyList<string> Hosts { get; init; } = [];

    /// <summary>Who may come in, and at what level.</summary>
    public IReadOnlyList<AllowedPrincipal> Allowed { get; init; } = [];

    /// <summary>Whether a browser on a domain PC may sign in with its ticket.</summary>
    public bool WindowsSignIn { get; init; }

    /// <summary>What a session started by the domain carries. A new one ends every such session.</summary>
    public string Stamp { get; init; } = string.Empty;

    /// <summary>A command that was made and not used yet.</summary>
    public PendingDomainCommand? Pending { get; init; }
}

/// <summary>A user or security group that may come in. One stored before there were levels has none, and may read.</summary>
/// <param name="Sid">Its identifier.</param>
/// <param name="Name">Its account name.</param>
/// <param name="Kind">Which of the two.</param>
/// <param name="Access">What they may do.</param>
public sealed record AllowedPrincipal(string Sid, string Name, DomainPrincipalKind Kind, AccessLevel Access = AccessLevel.Read);

/// <summary>What the ready-made command will create, until Wondarr has connected with it.</summary>
/// <param name="Domain">The domain.</param>
/// <param name="Controller">The one controller to use, if one was named.</param>
/// <param name="AccountName">The account the command makes.</param>
/// <param name="ProtectedPassword">The password in the command, encrypted.</param>
/// <param name="Hosts">The web addresses.</param>
public sealed record PendingDomainCommand(string Domain, string? Controller, string AccountName, string ProtectedPassword, IReadOnlyList<string> Hosts);

/// <summary>A value that cannot be used, with the field it belongs to.</summary>
public sealed class DomainSignInException : Exception
{
    /// <summary>Initialises a new instance of the <see cref="DomainSignInException"/> class.</summary>
    /// <param name="field">The camelCase field name.</param>
    /// <param name="message">What to change.</param>
    public DomainSignInException(string field, string message)
        : base(message) => Field = field;

    /// <summary>The camelCase name of the field at fault.</summary>
    public string Field { get; }
}

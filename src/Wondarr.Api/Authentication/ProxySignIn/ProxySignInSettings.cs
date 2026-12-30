namespace Wondarr.Api.Authentication.ProxySignIn;

/// <summary>Sign-in by a reverse proxy that sends the person's name in a header (ADR-0016), one row of the <c>setting</c> table.</summary>
public sealed record ProxySignInSettings
{
    /// <summary>The header Authelia and others send the name in.</summary>
    public const string DefaultUserHeader = "Remote-User";

    /// <summary>Whether the proxy's word is taken.</summary>
    public bool Enabled { get; init; }

    /// <summary>The header the name comes in.</summary>
    public string UserHeader { get; init; } = DefaultUserHeader;

    /// <summary>Who may come in, by the name the proxy sends.</summary>
    public IReadOnlyList<string> AllowedUsers { get; init; } = [];

    /// <summary>The proxy key, encrypted with the key ring in <c>/config/asp</c>.</summary>
    public string? ProtectedKey { get; init; }

    /// <summary>What a session started by the proxy carries. A new one ends every such session.</summary>
    public string Stamp { get; init; } = string.Empty;
}

/// <summary>The settings with the key readable; <see cref="Key"/> is <see langword="null"/> when there is none or it cannot be decrypted.</summary>
/// <param name="Settings">The stored settings.</param>
/// <param name="Key">The proxy key.</param>
public sealed record ProxySignInState(ProxySignInSettings Settings, string? Key);

/// <summary>A value that cannot be saved, with the field it belongs to.</summary>
public sealed class ProxySignInException : Exception
{
    /// <summary>Initialises a new instance of the <see cref="ProxySignInException"/> class.</summary>
    /// <param name="field">The camelCase field name.</param>
    /// <param name="message">What to change.</param>
    public ProxySignInException(string field, string message)
        : base(message) => Field = field;

    /// <summary>The camelCase name of the field at fault.</summary>
    public string Field { get; }
}

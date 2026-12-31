using Wondarr.Core.Persistence;

namespace Wondarr.Core.Domain;

/// <summary>What a user may do (ADR-0017). A higher level includes the lower ones.</summary>
public enum AccessLevel
{
    /// <summary>Browse the library and request music.</summary>
    Read = 1,

    /// <summary>Also add, search, edit and delete songs, match files and settle requests.</summary>
    Manage = 2,

    /// <summary>Everything, including settings, system, users and the API key.</summary>
    Admin = 3,
}

/// <summary>A user of the app (ADR-0017), stored in the <c>account</c> table.</summary>
public sealed class Account : EntityBase
{
    /// <summary>Gets or sets the name they type to sign in with a Wondarr password; unique, any case.</summary>
    public string? Username { get; set; }

    /// <summary>Gets or sets the password's salt, base64; <see langword="null"/> without a Wondarr password.</summary>
    public string? Salt { get; set; }

    /// <summary>Gets or sets the password's hash, base64; <see langword="null"/> without a Wondarr password.</summary>
    public string? Hash { get; set; }

    /// <summary>Gets or sets the rounds the hash was made with.</summary>
    public int Iterations { get; set; }

    /// <summary>Gets or sets the identifier of their domain account; unique.</summary>
    public string? DomainSid { get; set; }

    /// <summary>Gets or sets the domain account as <c>DOMAIN\name</c>, refreshed at every sign-in.</summary>
    public string? DomainName { get; set; }

    /// <summary>Gets or sets the name the proxy sends for them; unique, any case.</summary>
    public string? ProxyName { get; set; }

    /// <summary>
    /// Gets or sets their own level; <see langword="null"/> takes the one the domain or proxy list gives them.
    /// Never <see langword="null"/> for somebody who has only a Wondarr password.
    /// </summary>
    public AccessLevel? Access { get; set; }

    /// <summary>Gets or sets the level the domain or proxy list gave them last.</summary>
    public AccessLevel? ListedAccess { get; set; }

    /// <summary>Gets or sets a value indicating whether they may sign in.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets the value every session of theirs carries; a new one ends them all.</summary>
    public string SessionStamp { get; set; } = string.Empty;

    /// <summary>Gets or sets when they last signed in.</summary>
    public DateTime? LastSignInAt { get; set; }

    /// <summary>What the menu, the log and their requests call them.</summary>
    public string DisplayName => DomainName ?? Username ?? ProxyName ?? string.Empty;

    /// <summary>The level that counts.</summary>
    public AccessLevel EffectiveAccess => Access ?? ListedAccess ?? AccessLevel.Read;

    /// <summary>Whether they can sign in with a Wondarr password.</summary>
    public bool HasPassword => Username is not null && Hash is not null;
}

namespace Wondarr.Api.Authentication.DomainSignIn;

/// <summary>What somebody typed as a username, taken apart.</summary>
internal static class DomainLoginName
{
    /// <summary>
    /// The name to look for in the domain, or <see langword="null"/> when what was typed belongs to another one.
    /// <c>name</c>, <c>DOMAIN\name</c> and <c>name@domain</c> all mean the same account; any other
    /// <c>name@somewhere</c> is kept whole, because a domain can give its users such names.
    /// </summary>
    /// <param name="typed">What was typed.</param>
    /// <param name="shortDomainName">The name in front of the backslash.</param>
    /// <param name="domain">The domain's DNS name.</param>
    public static string? InDomain(string typed, string shortDomainName, string domain)
    {
        var name = typed.Trim();
        var slash = name.IndexOf('\\', StringComparison.Ordinal);

        if (slash >= 0)
        {
            var prefix = name[..slash];
            name = name[(slash + 1)..];

            return name.Length > 0 && IsDomain(prefix, shortDomainName, domain) ? name : null;
        }

        var at = name.LastIndexOf('@');

        if (at > 0 && name[(at + 1)..].Equals(domain, StringComparison.OrdinalIgnoreCase))
        {
            name = name[..at];
        }

        return name.Length > 0 ? name : null;
    }

    /// <summary>Whether what was typed says itself that it means a domain account.</summary>
    /// <param name="typed">What was typed.</param>
    public static bool IsQualified(string typed) =>
        typed.Contains('\\', StringComparison.Ordinal) || typed.Contains('@', StringComparison.Ordinal);

    private static bool IsDomain(string prefix, string shortDomainName, string domain) =>
        prefix.Equals(shortDomainName, StringComparison.OrdinalIgnoreCase) || prefix.Equals(domain, StringComparison.OrdinalIgnoreCase);
}

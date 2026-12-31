using System.Text.Json;
using System.Text.Json.Serialization;
using Wondarr.Core.Domain;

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

    /// <summary>Who may come in, and at what level.</summary>
    public IReadOnlyList<AllowedProxyUser> AllowedUsers { get; init; } = [];

    /// <summary>The proxy key, encrypted with the key ring in <c>/config/asp</c>.</summary>
    public string? ProtectedKey { get; init; }

    /// <summary>What a session started by the proxy carries. A new one ends every such session.</summary>
    public string Stamp { get; init; } = string.Empty;
}

/// <summary>Somebody the proxy may name.</summary>
/// <param name="Name">The name the proxy sends.</param>
/// <param name="Access">What they may do.</param>
[JsonConverter(typeof(AllowedProxyUserConverter))]
public sealed record AllowedProxyUser(string Name, AccessLevel Access);

/// <summary>Reads a stored entry. One from before there were levels is just the name, and may read.</summary>
internal sealed class AllowedProxyUserConverter : JsonConverter<AllowedProxyUser>
{
    /// <inheritdoc />
    public override AllowedProxyUser Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return new AllowedProxyUser(reader.GetString()!, AccessLevel.Read);
        }

        using var entry = JsonDocument.ParseValue(ref reader);
        var level = entry.RootElement.TryGetProperty("access", out var access) ? access.GetString() : null;

        return new AllowedProxyUser(
            entry.RootElement.GetProperty("name").GetString()!,
            Enum.TryParse<AccessLevel>(level, out var known) && Enum.IsDefined(known) ? known : AccessLevel.Read);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, AllowedProxyUser value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("name", value.Name);
        writer.WriteString("access", value.Access.ToString());
        writer.WriteEndObject();
    }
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

using System.Globalization;
using System.Text;

namespace Wondarr.ActiveDirectory;

/// <summary>Checks and converts the names a domain is made of.</summary>
public static class DomainNames
{
    /// <summary>The longest computer name a domain takes.</summary>
    public const int MaxComputerName = 15;

    /// <summary>Whether <paramref name="value"/> can be a DNS name with at least two labels. An address is not one.</summary>
    /// <param name="value">The name.</param>
    public static bool IsDnsName(string? value) =>
        value is { Length: > 0 and <= 253 } &&
        value.Contains('.', StringComparison.Ordinal) &&
        value.Split('.').All(IsLabel) &&
        !value.Split('.')[^1].All(char.IsAsciiDigit);

    /// <summary>Whether <paramref name="value"/> can be the name of a computer account.</summary>
    /// <param name="value">The name, without the dollar sign.</param>
    public static bool IsComputerName(string? value) =>
        value is { Length: > 0 and <= MaxComputerName } && IsLabel(value) && !value.All(char.IsAsciiDigit);

    /// <summary>The distinguished name of a domain: <c>example.lan</c> is <c>DC=example,DC=lan</c>.</summary>
    /// <param name="domain">A checked DNS name.</param>
    public static string BaseDn(string domain)
    {
        ArgumentNullException.ThrowIfNull(domain);

        return string.Join(',', domain.Split('.').Select(label => "DC=" + label.ToLowerInvariant()));
    }

    /// <summary>Escapes a value for use inside a distinguished name (RFC 4514).</summary>
    /// <param name="value">The value.</param>
    public static string EscapeDnValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var escaped = new StringBuilder(value.Length);

        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            var edge = (index == 0 && character is ' ' or '#') || (index == value.Length - 1 && character == ' ');

            if (character < ' ')
            {
                escaped.Append('\\').Append(((int)character).ToString("x2", CultureInfo.InvariantCulture));
            }
            else
            {
                if (edge || character is ',' or '+' or '"' or '\\' or '<' or '>' or ';' or '=')
                {
                    escaped.Append('\\');
                }

                escaped.Append(character);
            }
        }

        return escaped.ToString();
    }

    private static bool IsLabel(string label) =>
        label.Length is > 0 and <= 63 &&
        label[0] != '-' &&
        label[^1] != '-' &&
        label.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');
}

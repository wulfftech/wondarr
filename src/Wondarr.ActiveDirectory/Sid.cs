using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Wondarr.ActiveDirectory;

/// <summary>Security identifiers, as the directory stores them and as people write them.</summary>
public static class Sid
{
    private const int HeaderLength = 8;
    private const int MaxParts = 15;

    /// <summary>Reads the stored form.</summary>
    /// <param name="value">The bytes of an <c>objectSid</c> or <c>tokenGroups</c> value.</param>
    /// <exception cref="FormatException">The value is not a security identifier.</exception>
    public static string Read(ReadOnlySpan<byte> value)
    {
        if (value.Length < HeaderLength || value[0] != 1 || value[1] > MaxParts || value.Length != HeaderLength + (4 * value[1]))
        {
            throw new FormatException("Not a security identifier.");
        }

        var authority = ((ulong)BinaryPrimitives.ReadUInt16BigEndian(value[2..]) << 32) | BinaryPrimitives.ReadUInt32BigEndian(value[4..]);
        var text = new StringBuilder("S-1-").Append(authority.ToString(CultureInfo.InvariantCulture));

        for (var part = 0; part < value[1]; part++)
        {
            text.Append('-').Append(BinaryPrimitives
                .ReadUInt32LittleEndian(value[(HeaderLength + (4 * part))..])
                .ToString(CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }

    /// <summary>Makes the stored form.</summary>
    /// <param name="value">The written form, <c>S-1-5-21-…</c>.</param>
    /// <exception cref="FormatException">The value is not a security identifier.</exception>
    public static byte[] ToBytes(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var parts = value.Split('-');

        if (parts.Length < 4 || parts.Length > MaxParts + 3 || parts[0] != "S" || parts[1] != "1" ||
            !ulong.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var authority) ||
            authority >> 48 != 0)
        {
            throw new FormatException("Not a security identifier.");
        }

        var bytes = new byte[HeaderLength + (4 * (parts.Length - 3))];
        bytes[0] = 1;
        bytes[1] = (byte)(parts.Length - 3);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2), (ushort)(authority >> 32));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4), (uint)authority);

        for (var index = 3; index < parts.Length; index++)
        {
            if (!uint.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out var part))
            {
                throw new FormatException("Not a security identifier.");
            }

            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(HeaderLength + (4 * (index - 3))), part);
        }

        return bytes;
    }

    /// <summary>Makes the stored form, or <see langword="null"/> when the value is not a security identifier.</summary>
    /// <param name="value">The written form.</param>
    public static byte[]? TryToBytes(string value)
    {
        try
        {
            return ToBytes(value);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="sid"/> belongs to the domain <paramref name="domainSid"/>, not to another one or to the machine itself.</summary>
    /// <param name="sid">The identifier of a user or group.</param>
    /// <param name="domainSid">The identifier of the domain.</param>
    public static bool IsIn(string sid, string domainSid)
    {
        ArgumentNullException.ThrowIfNull(sid);
        ArgumentNullException.ThrowIfNull(domainSid);

        var last = sid.LastIndexOf('-');

        return last > 0 && domainSid.Length > 0 && sid.AsSpan(0, last).SequenceEqual(domainSid);
    }
}

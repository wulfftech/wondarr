using System.Formats.Asn1;
using System.Text;

namespace Wondarr.ActiveDirectory.Ldap;

/// <summary>The LDAP operations Wondarr uses, by their tag (RFC 4511).</summary>
internal enum LdapOperation
{
    BindRequest = 0,
    BindResponse = 1,
    SearchRequest = 3,
    SearchEntry = 4,
    SearchDone = 5,
    ModifyRequest = 6,
    ModifyResponse = 7,
    AddRequest = 8,
    AddResponse = 9,
    DeleteRequest = 10,
    DeleteResponse = 11,
    SearchReference = 19,
}

/// <summary>How far below its base a search looks.</summary>
internal enum LdapScope
{
    Base = 0,
    Subtree = 2,
}

/// <summary>A search condition. Values are data and never parsed as filter text, so nothing in a name can change the question.</summary>
internal abstract record LdapFilter
{
    public static LdapFilter Equal(string attribute, string value) => new Equality(attribute, Encoding.UTF8.GetBytes(value));

    public static LdapFilter Equal(string attribute, byte[] value) => new Equality(attribute, value);

    /// <summary>Matches a value with <paramref name="part"/> anywhere in it.</summary>
    public static LdapFilter Contains(string attribute, string part) => new Substring(attribute, Encoding.UTF8.GetBytes(part));

    public static LdapFilter Any(params LdapFilter[] filters) => new Several(1, filters);

    public static LdapFilter All(params LdapFilter[] filters) => new Several(0, filters);

    /// <summary>Matches everything.</summary>
    public static LdapFilter Everything { get; } = new Present("objectClass");

    public abstract void Write(AsnWriter writer);

    private sealed record Equality(string Attribute, byte[] Value) : LdapFilter
    {
        public override void Write(AsnWriter writer)
        {
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 3)))
            {
                writer.WriteOctetString(Encoding.UTF8.GetBytes(Attribute));
                writer.WriteOctetString(Value);
            }
        }
    }

    private sealed record Substring(string Attribute, byte[] Part) : LdapFilter
    {
        public override void Write(AsnWriter writer)
        {
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 4)))
            {
                writer.WriteOctetString(Encoding.UTF8.GetBytes(Attribute));

                using (writer.PushSequence())
                {
                    writer.WriteOctetString(Part, new Asn1Tag(TagClass.ContextSpecific, 1));
                }
            }
        }
    }

    /// <summary>All of the filters (tag 0) or any of them (tag 1).</summary>
    private sealed record Several(int Tag, LdapFilter[] Filters) : LdapFilter
    {
        public override void Write(AsnWriter writer)
        {
            using (writer.PushSetOf(new Asn1Tag(TagClass.ContextSpecific, Tag)))
            {
                foreach (var filter in Filters)
                {
                    filter.Write(writer);
                }
            }
        }
    }

    private sealed record Present(string Attribute) : LdapFilter
    {
        public override void Write(AsnWriter writer) =>
            writer.WriteOctetString(Encoding.UTF8.GetBytes(Attribute), new Asn1Tag(TagClass.ContextSpecific, 7));
    }
}

/// <summary>One found object.</summary>
/// <param name="Dn">Its distinguished name.</param>
/// <param name="Attributes">The attributes asked for that it has and this account may read.</param>
internal sealed record LdapEntry(string Dn, IReadOnlyDictionary<string, IReadOnlyList<byte[]>> Attributes)
{
    public byte[]? Bytes(string attribute) => Attributes.TryGetValue(attribute, out var values) && values.Count > 0 ? values[0] : null;

    public string? Text(string attribute) => Bytes(attribute) is { } value ? Encoding.UTF8.GetString(value) : null;

    public long? Number(string attribute) =>
        long.TryParse(Text(attribute), System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : null;

    public IReadOnlyList<byte[]> All(string attribute) => Attributes.TryGetValue(attribute, out var values) ? values : [];
}

/// <summary>How an operation ended.</summary>
/// <param name="Code">0 is success.</param>
/// <param name="Message">The server's words.</param>
/// <param name="ServerCredentials">The answer to a bind.</param>
internal sealed record LdapResult(int Code, string Message, byte[]? ServerCredentials = null)
{
    public const int Success = 0;
    public const int SizeLimitExceeded = 4;
    public const int ConstraintViolation = 19;
    public const int NoSuchObject = 32;
    public const int InsufficientAccess = 50;
    public const int UnwillingToPerform = 53;
    public const int AlreadyExists = 68;
}

/// <summary>Writes and reads LDAP messages.</summary>
internal static class LdapMessage
{
    private const int MaxDepthOfReferrals = 0;

    public static byte[] Bind(int id, string mechanism, ReadOnlySpan<byte> credentials)
    {
        var writer = Begin(id, out var message);

        using (writer.PushSequence(Tag(LdapOperation.BindRequest)))
        {
            writer.WriteInteger(3);
            writer.WriteOctetString([]);

            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 3)))
            {
                writer.WriteOctetString(Encoding.UTF8.GetBytes(mechanism));
                writer.WriteOctetString(credentials);
            }
        }

        return End(writer, message);
    }

    public static byte[] Search(int id, string baseDn, LdapScope scope, LdapFilter filter, int sizeLimit, IReadOnlyList<string> attributes)
    {
        var writer = Begin(id, out var message);

        using (writer.PushSequence(Tag(LdapOperation.SearchRequest)))
        {
            writer.WriteOctetString(Encoding.UTF8.GetBytes(baseDn));
            writer.WriteEncodedValue([0x0A, 0x01, (byte)scope]);
            writer.WriteEncodedValue([0x0A, 0x01, MaxDepthOfReferrals]);
            writer.WriteInteger(sizeLimit);
            writer.WriteInteger(10);
            writer.WriteBoolean(false);
            filter.Write(writer);

            using (writer.PushSequence())
            {
                foreach (var attribute in attributes)
                {
                    writer.WriteOctetString(Encoding.UTF8.GetBytes(attribute));
                }
            }
        }

        return End(writer, message);
    }

    public static byte[] Add(int id, string dn, IReadOnlyDictionary<string, byte[][]> attributes)
    {
        var writer = Begin(id, out var message);

        using (writer.PushSequence(Tag(LdapOperation.AddRequest)))
        {
            writer.WriteOctetString(Encoding.UTF8.GetBytes(dn));

            using (writer.PushSequence())
            {
                foreach (var (name, values) in attributes)
                {
                    WriteAttribute(writer, name, values);
                }
            }
        }

        return End(writer, message);
    }

    /// <summary>Replaces every value of one attribute.</summary>
    public static byte[] Replace(int id, string dn, string attribute, byte[][] values)
    {
        var writer = Begin(id, out var message);

        using (writer.PushSequence(Tag(LdapOperation.ModifyRequest)))
        {
            writer.WriteOctetString(Encoding.UTF8.GetBytes(dn));

            using (writer.PushSequence())
            using (writer.PushSequence())
            {
                writer.WriteEncodedValue([0x0A, 0x01, 0x02]);
                WriteAttribute(writer, attribute, values);
            }
        }

        return End(writer, message);
    }

    public static byte[] Delete(int id, string dn)
    {
        var writer = Begin(id, out var message);
        writer.WriteOctetString(Encoding.UTF8.GetBytes(dn), Tag(LdapOperation.DeleteRequest));

        return End(writer, message);
    }

    /// <summary>
    /// How long the first message in <paramref name="data"/> is, or <see langword="null"/> when it is not all there.
    /// </summary>
    /// <exception cref="InvalidDataException">It does not start with a message.</exception>
    public static int? MeasureFirst(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2)
        {
            return null;
        }

        // A SEQUENCE with a length that is given: LDAP allows no other form (RFC 4511, 5.1).
        if (data[0] != 0x30 || data[1] is 0x80 or > 0x84)
        {
            throw new InvalidDataException("The answer is not an LDAP message.");
        }

        long length = data[1];
        var header = 2;

        if (length > 0x80)
        {
            header += (int)length - 0x80;

            if (data.Length < header)
            {
                return null;
            }

            length = 0;

            foreach (var part in data[2..header])
            {
                length = (length << 8) | part;
            }
        }

        return data.Length >= header + length ? (int)(header + length) : null;
    }

    /// <summary>The number and the kind of a message, and the reader at its body.</summary>
    public static (int Id, LdapOperation Operation, AsnReader Body) Open(ReadOnlyMemory<byte> message)
    {
        var sequence = new AsnReader(message, AsnEncodingRules.BER).ReadSequence();

        if (!sequence.TryReadInt32(out var id))
        {
            throw new InvalidDataException("The message has no number.");
        }

        var tag = sequence.PeekTag();

        if (tag.TagClass != TagClass.Application)
        {
            throw new InvalidDataException("The message is not an LDAP operation.");
        }

        return (id, (LdapOperation)tag.TagValue, sequence.ReadSequence(tag));
    }

    public static LdapResult ReadResult(AsnReader body)
    {
        var code = 0;

        foreach (var part in body.ReadEnumeratedBytes().Span)
        {
            code = (code << 8) | part;
        }

        body.ReadOctetString();
        var text = Encoding.UTF8.GetString(body.ReadOctetString()).TrimEnd('\0', '\r', '\n');
        byte[]? credentials = null;

        while (body.HasData)
        {
            var tag = body.PeekTag();

            if (tag.TagClass == TagClass.ContextSpecific && tag.TagValue == 7)
            {
                credentials = body.ReadOctetString(tag);
            }
            else
            {
                body.ReadEncodedValue();
            }
        }

        return new LdapResult(code, text, credentials);
    }

    public static LdapEntry ReadEntry(AsnReader body)
    {
        var dn = Encoding.UTF8.GetString(body.ReadOctetString());
        var attributes = new Dictionary<string, IReadOnlyList<byte[]>>(StringComparer.OrdinalIgnoreCase);
        var list = body.ReadSequence();

        while (list.HasData)
        {
            var attribute = list.ReadSequence();
            var name = Encoding.UTF8.GetString(attribute.ReadOctetString());
            var set = attribute.ReadSetOf(skipSortOrderValidation: true);
            var values = new List<byte[]>();

            while (set.HasData)
            {
                values.Add(set.ReadOctetString());
            }

            attributes[name] = values;
        }

        return new LdapEntry(dn, attributes);
    }

    private static void WriteAttribute(AsnWriter writer, string name, byte[][] values)
    {
        using (writer.PushSequence())
        {
            writer.WriteOctetString(Encoding.UTF8.GetBytes(name));

            using (writer.PushSetOf())
            {
                foreach (var value in values)
                {
                    writer.WriteOctetString(value);
                }
            }
        }
    }

    private static Asn1Tag Tag(LdapOperation operation) => new(TagClass.Application, (int)operation);

    private static AsnWriter Begin(int id, out AsnWriter.Scope message)
    {
        var writer = new AsnWriter(AsnEncodingRules.BER);
        message = writer.PushSequence();
        writer.WriteInteger(id);

        return writer;
    }

    private static byte[] End(AsnWriter writer, AsnWriter.Scope message)
    {
        message.Dispose();

        return writer.Encode();
    }
}

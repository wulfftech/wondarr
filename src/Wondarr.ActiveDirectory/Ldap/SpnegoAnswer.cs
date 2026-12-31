using System.Formats.Asn1;

namespace Wondarr.ActiveDirectory.Ldap;

/// <summary>
/// Reads the domain controller's half of the sign-in: a SPNEGO <c>NegTokenResp</c> (RFC 4178) with the Kerberos
/// answer inside. Kerberos.NET reads the state in it as an INTEGER, where it is an ENUMERATED, and gives up.
/// </summary>
internal static class SpnegoAnswer
{
    private const byte GssHeader = 0x60;

    /// <summary>The Kerberos <c>AP-REP</c> inside <paramref name="answer"/>.</summary>
    /// <exception cref="InvalidDataException">There is none.</exception>
    public static ReadOnlyMemory<byte> ReadApRep(ReadOnlyMemory<byte> answer)
    {
        try
        {
            var response = new AsnReader(answer, AsnEncodingRules.BER)
                .ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 1))
                .ReadSequence();

            while (response.HasData)
            {
                var tag = response.PeekTag();

                if (tag.TagValue == 2)
                {
                    return Unwrap(response.ReadSequence(tag).ReadOctetString());
                }

                response.ReadEncodedValue();
            }
        }
        catch (AsnContentException exception)
        {
            throw new InvalidDataException("The sign-in answer cannot be read.", exception);
        }

        throw new InvalidDataException("The sign-in answer has no Kerberos part.");
    }

    // GSS framing (RFC 2743): [APPLICATION 0] { the mechanism, two bytes for the kind of token, the token }.
    private static ReadOnlyMemory<byte> Unwrap(byte[] token)
    {
        if (token.Length == 0 || token[0] != GssHeader)
        {
            return token;
        }

        var tag = AsnDecoder.ReadEncodedValue(token, AsnEncodingRules.BER, out var start, out var length, out _);

        if (tag.TagClass != TagClass.Application)
        {
            throw new InvalidDataException("The sign-in answer is framed wrongly.");
        }

        AsnDecoder.ReadEncodedValue(token.AsSpan(start, length), AsnEncodingRules.BER, out _, out _, out var mechanism);

        return length >= mechanism + 2 && token[start + mechanism] == 2 && token[start + mechanism + 1] == 0
            ? token.AsMemory(start + mechanism + 2, length - mechanism - 2)
            : throw new InvalidDataException("The sign-in answer is not an AP-REP.");
    }
}

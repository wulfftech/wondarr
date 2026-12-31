using System.Formats.Asn1;
using System.Text;
using FluentAssertions;
using Kerberos.NET.Crypto;
using Wondarr.ActiveDirectory.Ldap;
using Xunit;

namespace Wondarr.ActiveDirectory.Tests;

/// <summary>The LDAP messages and the encryption around them, without a server.</summary>
public sealed class LdapTests
{
    private static readonly KerberosKey Key = new(Convert.FromHexString("000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f"), etype: EncryptionType.AES256_CTS_HMAC_SHA1_96);

    [Fact]
    public void A_search_is_written_the_way_the_standard_says()
    {
        var message = LdapMessage.Search(2, "DC=a", LdapScope.Subtree, LdapFilter.Equal("cn", "x"), 5, ["cn"]);

        Convert.ToHexStringLower(message).Should().Be("3029020102" + "6324" + "0404" + "44433d61" + "0a0102" + "0a0100" + "020105" + "02010a" + "010100" + "a307" + "0402636e" + "040178" + "3004" + "0402636e");
    }

    [Theory]
    [InlineData("*")]
    [InlineData("*)(objectClass=*")]
    [InlineData("a\\2a")]
    public void A_name_is_a_value_and_never_a_pattern(string name)
    {
        var message = LdapMessage.Search(1, "DC=a", LdapScope.Subtree, LdapFilter.Equal("sAMAccountName", name), 5, []);
        var (_, _, body) = LdapMessage.Open(message);

        for (var skip = 0; skip < 6; skip++)
        {
            body.ReadEncodedValue();
        }

        var equality = body.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 3));
        Encoding.UTF8.GetString(equality.ReadOctetString()).Should().Be("sAMAccountName");
        Encoding.UTF8.GetString(equality.ReadOctetString()).Should().Be(name);
    }

    [Fact]
    public void A_search_for_part_of_a_name_is_written_the_way_the_standard_says()
    {
        var message = LdapMessage.Search(2, "DC=a", LdapScope.Subtree, LdapFilter.All(LdapFilter.Equal("cn", "x"), LdapFilter.Contains("cn", "*")), 5, ["cn"]);

        // The star is a byte like any other: it is inside the part to look for, not a pattern.
        Convert.ToHexStringLower(message).Should().EndWith("a014" + "a307" + "0402636e" + "040178" + "a409" + "0402636e" + "3003" + "81012a" + "3004" + "0402636e");
    }

    [Fact]
    public void An_answer_is_read_with_its_values()
    {
        var writer = new AsnWriter(AsnEncodingRules.BER);

        using (writer.PushSequence())
        {
            writer.WriteInteger(7);

            using (writer.PushSequence(new Asn1Tag(TagClass.Application, 4)))
            {
                writer.WriteOctetString("CN=x"u8);

                using (writer.PushSequence())
                using (writer.PushSequence())
                {
                    writer.WriteOctetString("pwdLastSet"u8);

                    using (writer.PushSetOf())
                    {
                        writer.WriteOctetString("134000000000000000"u8);
                    }
                }
            }
        }

        var (id, operation, body) = LdapMessage.Open(writer.Encode());
        var entry = LdapMessage.ReadEntry(body);

        id.Should().Be(7);
        operation.Should().Be(LdapOperation.SearchEntry);
        entry.Dn.Should().Be("CN=x");
        entry.Number("PWDLASTSET").Should().Be(134000000000000000);
        entry.Number("accountExpires").Should().BeNull();
    }

    [Fact]
    public void A_sealed_message_can_be_opened_by_the_other_side_only_and_once()
    {
        var ours = new SealedMessages(Key, fromAcceptor: true, 40);
        var theirs = new SealedMessages(Key, fromAcceptor: true, 90, isAcceptor: true);
        var first = ours.Seal("one"u8);
        var second = ours.Seal("two"u8);

        Encoding.UTF8.GetString(theirs.Open(first)).Should().Be("one");
        Encoding.UTF8.GetString(first).Should().NotContain("one");
        FluentActions.Invoking(() => theirs.Open(first)).Should().Throw<InvalidDataException>("it was seen before");
        Encoding.UTF8.GetString(theirs.Open(second)).Should().Be("two");

        // A message of our own sent back to us is not an answer.
        FluentActions.Invoking(() => ours.Open(second)).Should().Throw<InvalidDataException>();
        Encoding.UTF8.GetString(ours.Open(theirs.Seal("answer"u8))).Should().Be("answer");
    }

    [Fact]
    public void A_rotated_message_is_the_same_message()
    {
        // Windows moves the end of the block to the front and says by how much.
        var theirs = new SealedMessages(Key, fromAcceptor: false, 1, isAcceptor: true);
        var token = theirs.Seal("rotated"u8);
        var body = token[16..];
        const int by = 28;
        byte[] rotated = [.. token[..6], 0, by, .. token[8..16], .. body[^by..], .. body[..^by]];

        Encoding.UTF8.GetString(new SealedMessages(Key, fromAcceptor: false, 1).Open(rotated)).Should().Be("rotated");
    }

    [Fact]
    public void A_changed_message_is_refused()
    {
        var token = new SealedMessages(Key, fromAcceptor: false, 1, isAcceptor: true).Seal("the answer"u8);

        foreach (var position in new[] { 0, 2, 3, 5, 15, 16, 30, token.Length - 1 })
        {
            var changed = token.ToArray();
            changed[position] ^= 1;
            FluentActions.Invoking(() => new SealedMessages(Key, fromAcceptor: false, 1).Open(changed))
                .Should().Throw<Exception>($"byte {position} was changed");
        }

        FluentActions.Invoking(() => new SealedMessages(Key, fromAcceptor: false, 1).Open(token.AsSpan(0, 10)))
            .Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void A_dropped_message_is_noticed()
    {
        var theirs = new SealedMessages(Key, fromAcceptor: false, 1, isAcceptor: true);
        var ours = new SealedMessages(Key, fromAcceptor: false, 1);
        ours.Open(theirs.Seal("one"u8));
        theirs.Seal("two"u8);

        FluentActions.Invoking(() => ours.Open(theirs.Seal("three"u8))).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void The_first_message_has_to_be_the_first_one()
    {
        var theirs = new SealedMessages(Key, fromAcceptor: false, 70, isAcceptor: true);
        theirs.Seal("dropped"u8);
        var second = theirs.Seal("second"u8);

        FluentActions.Invoking(() => new SealedMessages(Key, fromAcceptor: false, 1, firstAnswer: 70).Open(second))
            .Should().Throw<InvalidDataException>();
        Encoding.UTF8.GetString(new SealedMessages(Key, fromAcceptor: false, 1, firstAnswer: 71).Open(second)).Should().Be("second");
    }

    [Fact]
    public void A_message_is_taken_only_when_all_of_it_is_there()
    {
        var message = LdapMessage.Search(1, "DC=a", LdapScope.Base, LdapFilter.Equal("cn", new string('x', 300)), 1, []);
        byte[] two = [.. message, .. message];

        LdapMessage.MeasureFirst(two).Should().Be(message.Length);

        foreach (var part in new[] { 0, 1, 2, 3, message.Length - 1 })
        {
            LdapMessage.MeasureFirst(message.AsSpan(0, part)).Should().BeNull($"only {part} bytes are there");
        }

        foreach (var wrong in new byte[][] { [0x31, 0x00], [0x30, 0x80], [0x30, 0x85, 0, 0, 0, 0, 0] })
        {
            FluentActions.Invoking(() => LdapMessage.MeasureFirst(wrong)).Should().Throw<InvalidDataException>();
        }
    }

    [Fact]
    public void The_kerberos_answer_is_found_inside_the_sign_in_answer()
    {
        // NegTokenResp { accept-completed, the mechanism, the token } with and without the GSS framing.
        byte[] framed = [0x60, 0x0F, 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x12, 0x01, 0x02, 0x02, 0x02, 0x00, 0x6F, 0x00];

        SpnegoAnswer.ReadApRep(Response(framed)).ToArray().Should().Equal(0x6F, 0x00);
        SpnegoAnswer.ReadApRep(Response([0x6F, 0x00])).ToArray().Should().Equal(0x6F, 0x00);
        FluentActions.Invoking(() => SpnegoAnswer.ReadApRep(Response(null))).Should().Throw<InvalidDataException>();
        FluentActions.Invoking(() => SpnegoAnswer.ReadApRep(new byte[] { 1, 2, 3 })).Should().Throw<InvalidDataException>();

        static byte[] Response(byte[]? token)
        {
            var writer = new AsnWriter(AsnEncodingRules.DER);

            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1)))
            using (writer.PushSequence())
            {
                using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0)))
                {
                    writer.WriteEncodedValue([0x0A, 0x01, 0x00]);
                }

                if (token is not null)
                {
                    using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 2)))
                    {
                        writer.WriteOctetString(token);
                    }
                }
            }

            return writer.Encode();
        }
    }
}

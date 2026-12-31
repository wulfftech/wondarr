using FluentAssertions;
using Xunit;

namespace Wondarr.ActiveDirectory.Tests;

/// <summary>Names, identifiers and DNS answers: everything that is read or built without a domain.</summary>
public sealed class NamesTests
{
    [Theory]
    [InlineData("example.lan", true)]
    [InlineData("ad.example.com", true)]
    [InlineData("example", false)]
    [InlineData("192.168.1.10", false)]
    [InlineData("dc1.example.lan/x", false)]
    [InlineData("-a.example.lan", false)]
    [InlineData("a..lan", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_domain_name_has_to_be_one(string? name, bool expected) =>
        DomainNames.IsDnsName(name).Should().Be(expected);

    [Theory]
    [InlineData("WONDARR", true)]
    [InlineData("ABCDEFGHIJKLMNO", true)]
    [InlineData("ABCDEFGHIJKLMNOP", false)]
    [InlineData("A B", false)]
    [InlineData("A$", false)]
    [InlineData("123", false)]
    public void A_computer_name_has_to_be_one(string name, bool expected) =>
        DomainNames.IsComputerName(name).Should().Be(expected);

    [Fact]
    public void A_domain_has_its_place_in_the_directory() =>
        DomainNames.BaseDn("AD.Example.com").Should().Be("DC=ad,DC=example,DC=com");

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("a,CN=b", "a\\,CN\\=b")]
    [InlineData(" #x ", "\\ #x\\ ")]
    [InlineData("a\nb", "a\\0ab")]
    public void A_name_cannot_escape_from_its_place(string value, string expected) =>
        DomainNames.EscapeDnValue(value).Should().Be(expected);

    [Fact]
    public void Identifiers_go_there_and_back()
    {
        foreach (var sid in new[] { "S-1-5-32-544", "S-1-5-21-1004336348-1177238915-682003330-512", "S-1-5-21-4294967295-0-1-1105" })
        {
            Sid.Read(Sid.ToBytes(sid)).Should().Be(sid);
        }
    }

    [Fact]
    public void Something_else_is_not_an_identifier()
    {
        foreach (var bytes in new byte[][] { [], [1, 1, 0, 0, 0, 0, 0, 5], [2, 0, 0, 0, 0, 0, 0, 5], [1, 200, 0, 0, 0, 0, 0, 5] })
        {
            FluentActions.Invoking(() => Sid.Read(bytes)).Should().Throw<FormatException>();
        }

        foreach (var text in new[] { "", "S-1-5", "S-2-5-21-1", "S-1-5-21-x", "S-1-5-21-1>,DC=x", "S-1-5-21--1", "S-1-5-4294967296" })
        {
            FluentActions.Invoking(() => Sid.ToBytes(text)).Should().Throw<FormatException>(text);
        }
    }

    [Theory]
    [InlineData("S-1-5-21-1-2-3-1105", true)]
    [InlineData("S-1-5-21-1-2-33-1105", false)]
    [InlineData("S-1-5-21-1-2-3", false)]
    [InlineData("S-1-5-32-544", false)]
    public void An_identifier_belongs_to_one_domain(string sid, bool expected) =>
        Sid.IsIn(sid, "S-1-5-21-1-2-3").Should().Be(expected);

    [Theory]
    [InlineData("WONDARR", 1, "WONDARR")]
    [InlineData("WONDARR", 2, "WONDARR2")]
    [InlineData("ABCDEFGHIJKLMNO", 3, "ABCDEFGHIJKLMN3")]
    public void A_taken_name_gets_a_number(string name, int attempt, string expected) =>
        DomainClient.Numbered(name, attempt).Should().Be(expected);

    [Fact]
    public void A_dns_answer_gives_the_servers_in_order()
    {
        // Two answers whose owner names point back at the question, as every DNS server writes them.
        var query = SrvLookup.BuildQuery(0x1234, "_ldap._tcp.example.lan");
        byte[] answer = [0x12, 0x34, 0x81, 0x80, 0, 1, 0, 2, 0, 0, 0, 0, .. query[12..], .. Record(10, 1, "dc2"), .. Record(0, 100, "dc1")];

        SrvLookup.Order(SrvLookup.Parse(answer, 0x1234)).Select(record => record.Host)
            .Should().Equal("dc1.example.lan", "dc2.example.lan");

        static byte[] Record(byte priority, byte weight, string host)
        {
            // "example.lan" starts 23 bytes in: 12 of header, then "_ldap" and "_tcp" with their lengths.
            byte[] target = [(byte)host.Length, .. System.Text.Encoding.ASCII.GetBytes(host), 0xC0, 23];

            return [0xC0, 12, 0, 33, 0, 1, 0, 0, 0, 60, 0, (byte)(6 + target.Length), 0, priority, 0, weight, 1, 133, .. target];
        }
    }

    [Fact]
    public void A_name_that_does_not_exist_has_no_servers() =>
        SrvLookup.Parse([0x12, 0x34, 0x81, 0x83, 0, 0, 0, 0, 0, 0, 0, 0], 0x1234).Should().BeEmpty();

    [Fact]
    public void A_wrong_or_broken_dns_answer_is_refused()
    {
        byte[][] answers =
        [
            [],
            [0x99, 0x99, 0x81, 0x80, 0, 0, 0, 0, 0, 0, 0, 0],
            [0x12, 0x34, 0x01, 0x00, 0, 0, 0, 0, 0, 0, 0, 0],
            [0x12, 0x34, 0x81, 0x82, 0, 0, 0, 0, 0, 0, 0, 0],
            [0x12, 0x34, 0x81, 0x80, 0, 0, 0, 5, 0, 0, 0, 0],
            [0x12, 0x34, 0x81, 0x80, 0, 1, 0, 0, 0, 0, 0, 0, 0xC0, 12, 0, 33, 0, 1],
            [0x12, 0x34, 0x81, 0x80, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 33, 0, 1, 0, 0, 0, 1, 0, 200],
        ];

        foreach (var answer in answers)
        {
            FluentActions.Invoking(() => SrvLookup.Parse(answer, 0x1234)).Should().Throw<InvalidDataException>(Convert.ToHexString(answer));
        }
    }
}

using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Wondarr.ActiveDirectory;

/// <summary>A server DNS names for a service.</summary>
/// <param name="Host">Its name.</param>
/// <param name="Priority">Lower is asked first.</param>
/// <param name="Weight">Among equals, how large a share it should get.</param>
internal sealed record SrvRecord(string Host, int Priority, int Weight);

/// <summary>
/// Asks DNS which machines are the domain controllers. .NET has no call for SRV records, and Kerberos.NET only
/// finds them on Windows. The answer is a hint and not trusted: a wrong machine cannot prove itself later.
/// </summary>
internal static class SrvLookup
{
    private const int SrvType = 33;
    private const byte TruncatedFlag = 0x02;
    private const int MaxPointers = 32;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    /// <summary>The servers for <paramref name="name"/>, best first; empty when DNS has none.</summary>
    /// <exception cref="DomainException">No DNS server answered.</exception>
    public static async Task<IReadOnlyList<SrvRecord>> FindAsync(string name, CancellationToken cancellationToken)
    {
        Exception? last = null;

        foreach (var server in DnsServers())
        {
            try
            {
                return Order(await AskAsync(server, name, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception exception) when (exception is SocketException or TimeoutException or IOException or InvalidDataException)
            {
                last = exception;
            }
        }

        throw new DomainException(DomainFailure.DomainNotFound, $"No DNS server answered for {name}.", last);
    }

    /// <summary>By priority, then the larger weight.</summary>
    internal static IReadOnlyList<SrvRecord> Order(IEnumerable<SrvRecord> records) =>
        [.. records.OrderBy(record => record.Priority).ThenByDescending(record => record.Weight).ThenBy(record => record.Host, StringComparer.Ordinal)];

    /// <summary>The question for the SRV records of <paramref name="name"/>.</summary>
    internal static byte[] BuildQuery(ushort id, string name)
    {
        var query = new List<byte> { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };

        foreach (var label in name.Split('.'))
        {
            query.Add((byte)label.Length);
            query.AddRange(Encoding.ASCII.GetBytes(label));
        }

        query.AddRange([0, 0, SrvType, 0, 1]);

        return [.. query];
    }

    /// <summary>Reads an answer; empty when the name does not exist.</summary>
    /// <exception cref="InvalidDataException">The answer is not one, or is not for this question.</exception>
    internal static IReadOnlyList<SrvRecord> Parse(ReadOnlySpan<byte> answer, ushort id)
    {
        try
        {
            if (answer.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(answer) != id || (answer[2] & 0x80) == 0)
            {
                throw new InvalidDataException("Not an answer to this question.");
            }

            var code = answer[3] & 0x0F;

            if (code is not (0 or 3))
            {
                throw new InvalidDataException($"The DNS server answered with error {code}.");
            }

            var position = 12;

            for (var question = BinaryPrimitives.ReadUInt16BigEndian(answer[4..]); question > 0; question--)
            {
                ReadName(answer, ref position);
                position += 4;
            }

            var records = new List<SrvRecord>();

            for (var left = BinaryPrimitives.ReadUInt16BigEndian(answer[6..]); left > 0; left--)
            {
                ReadName(answer, ref position);
                var type = BinaryPrimitives.ReadUInt16BigEndian(answer[position..]);
                var length = BinaryPrimitives.ReadUInt16BigEndian(answer[(position + 8)..]);
                position += 10;

                if (type == SrvType)
                {
                    var target = position + 6;
                    var host = ReadName(answer, ref target);

                    // A lone dot means the service is not offered.
                    if (host.Length > 0)
                    {
                        records.Add(new SrvRecord(
                            host,
                            BinaryPrimitives.ReadUInt16BigEndian(answer[position..]),
                            BinaryPrimitives.ReadUInt16BigEndian(answer[(position + 2)..])));
                    }
                }

                position += length;
            }

            return records;
        }
        catch (Exception exception) when (exception is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("The DNS answer is cut short.", exception);
        }
    }

    private static async Task<IReadOnlyList<SrvRecord>> AskAsync(IPAddress server, string name, CancellationToken cancellationToken)
    {
        var id = (ushort)RandomNumberGenerator.GetInt32(ushort.MaxValue + 1);
        var query = BuildQuery(id, name);
        using var udp = new UdpClient(server.AddressFamily);
        udp.Connect(server, 53);
        await udp.SendAsync(query, cancellationToken).ConfigureAwait(false);
        var answer = (await udp.ReceiveAsync(cancellationToken).AsTask().WaitAsync(Timeout, cancellationToken).ConfigureAwait(false)).Buffer;

        // A domain with many controllers has more of them than fit in one packet.
        return IsTruncated(answer)
            ? Parse(await AskOverTcpAsync(server, query, cancellationToken).WaitAsync(Timeout, cancellationToken).ConfigureAwait(false), id)
            : Parse(answer, id);
    }

    internal static bool IsTruncated(ReadOnlySpan<byte> answer) => answer.Length > 2 && (answer[2] & TruncatedFlag) != 0;

    private static async Task<byte[]> AskOverTcpAsync(IPAddress server, byte[] query, CancellationToken cancellationToken)
    {
        using var tcp = new TcpClient(server.AddressFamily);
        await tcp.ConnectAsync(server, 53, cancellationToken).ConfigureAwait(false);
        var stream = tcp.GetStream();
        await stream.WriteAsync((byte[])[(byte)(query.Length >> 8), (byte)query.Length, .. query], cancellationToken).ConfigureAwait(false);
        var head = new byte[2];
        await stream.ReadExactlyAsync(head, cancellationToken).ConfigureAwait(false);
        var answer = new byte[BinaryPrimitives.ReadUInt16BigEndian(head)];
        await stream.ReadExactlyAsync(answer, cancellationToken).ConfigureAwait(false);

        return answer;
    }

    private static List<IPAddress> DnsServers()
    {
        // On Linux .NET reads these from /etc/resolv.conf, which Docker points at its own resolver.
        var servers = NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus is OperationalStatus.Up or OperationalStatus.Unknown)
            .SelectMany(network => network.GetIPProperties().DnsAddresses)
            .Distinct()
            .Take(4)
            .ToList();

        return servers;
    }

    private static string ReadName(ReadOnlySpan<byte> message, ref int position)
    {
        var labels = new List<string>();
        var at = position;
        var jumps = 0;

        while (message[at] != 0)
        {
            if ((message[at] & 0xC0) == 0xC0)
            {
                if (jumps++ == 0)
                {
                    position = at + 2;
                }

                if (jumps > MaxPointers)
                {
                    throw new InvalidDataException("The DNS answer points at itself.");
                }

                at = BinaryPrimitives.ReadUInt16BigEndian(message[at..]) & 0x3FFF;
                continue;
            }

            labels.Add(Encoding.ASCII.GetString(message.Slice(at + 1, message[at])));
            at += message[at] + 1;
        }

        if (jumps == 0)
        {
            position = at + 1;
        }

        return string.Join('.', labels);
    }
}

using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Net.Sockets;
using System.Security.Cryptography;
using Kerberos.NET;
using Kerberos.NET.Client;
using Kerberos.NET.Crypto;
using Kerberos.NET.Entities;

namespace Wondarr.ActiveDirectory.Ldap;

/// <summary>
/// A connection to a domain controller on port 389, signed in with a Kerberos ticket and encrypted from then on
/// (<see cref="SealedMessages"/>). It knows the few operations Wondarr needs. Not for use by two callers at once.
/// </summary>
internal sealed class LdapConnection : IDisposable
{
    private const int Port = 389;

    // Before the sign-in nothing says who is answering, so little is accepted.
    private const int MaxOpenMessage = 64 * 1024;
    private const int MaxSealedMessage = 8 * 1024 * 1024;
    private const int MaxEntries = 1000;

    private const string KerberosMechanism = "1.2.840.113554.1.2.2";
    private const string SpnegoMechanism = "1.3.6.1.5.5.2";

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(15);

    private readonly TcpClient _tcp = new();
    private readonly Queue<byte[]> _pending = new();
    private byte[] _partial = [];
    private NetworkStream? _stream;
    private SealedMessages? _seal;
    private int _lastId;

    private LdapConnection()
    {
    }

    /// <summary>Connects to <paramref name="controller"/> and signs in as whoever <paramref name="client"/> is.</summary>
    /// <exception cref="DomainException">The controller refused, or could not prove itself.</exception>
    public static async Task<LdapConnection> OpenAsync(KerberosClient client, string controller, string domain, CancellationToken cancellationToken)
    {
        var connection = new LdapConnection();

        try
        {
            await connection._tcp.ConnectAsync(controller, Port, cancellationToken).AsTask()
                .WaitAsync(ConnectTimeout, cancellationToken).ConfigureAwait(false);
            connection._stream = connection._tcp.GetStream();
            await connection.SignInAsync(client, controller, domain, cancellationToken).ConfigureAwait(false);

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>Finds objects. More than <paramref name="limit"/> gives the first ones only.</summary>
    public async Task<IReadOnlyList<LdapEntry>> SearchAsync(
        string baseDn,
        LdapScope scope,
        LdapFilter filter,
        int limit,
        IReadOnlyList<string> attributes,
        CancellationToken cancellationToken)
    {
        var id = ++_lastId;
        await SendAsync(LdapMessage.Search(id, baseDn, scope, filter, limit, attributes), cancellationToken).ConfigureAwait(false);
        var entries = new List<LdapEntry>();

        while (true)
        {
            var (operation, body) = await ReceiveAsync(id, cancellationToken).ConfigureAwait(false);

            switch (operation)
            {
                case LdapOperation.SearchEntry when entries.Count < MaxEntries:
                    entries.Add(LdapMessage.ReadEntry(body));
                    break;
                case LdapOperation.SearchReference:
                    break;
                case LdapOperation.SearchDone:
                    var result = LdapMessage.ReadResult(body);

                    return result.Code switch
                    {
                        LdapResult.Success or LdapResult.SizeLimitExceeded => entries,
                        LdapResult.NoSuchObject => [],
                        _ => throw Failed("search", result),
                    };
                default:
                    throw new InvalidDataException($"A search was answered with {operation}.");
            }
        }
    }

    public Task<LdapResult> AddAsync(string dn, IReadOnlyDictionary<string, byte[][]> attributes, CancellationToken cancellationToken) =>
        ChangeAsync(id => LdapMessage.Add(id, dn, attributes), LdapOperation.AddResponse, cancellationToken);

    public Task<LdapResult> ReplaceAsync(string dn, string attribute, byte[][] values, CancellationToken cancellationToken) =>
        ChangeAsync(id => LdapMessage.Replace(id, dn, attribute, values), LdapOperation.ModifyResponse, cancellationToken);

    public Task<LdapResult> DeleteAsync(string dn, CancellationToken cancellationToken) =>
        ChangeAsync(id => LdapMessage.Delete(id, dn), LdapOperation.DeleteResponse, cancellationToken);

    /// <inheritdoc />
    public void Dispose() => _tcp.Dispose();

    /// <summary>The error for an operation the directory refused.</summary>
    public static DomainException Failed(string operation, LdapResult result) => new(
        result.Code switch
        {
            LdapResult.InsufficientAccess => DomainFailure.NotAllowed,
            LdapResult.AlreadyExists => DomainFailure.NameTaken,
            _ => DomainFailure.Unexpected,
        },
        $"The directory refused the {operation} with error {result.Code}: {result.Message}");

    private async Task<LdapResult> ChangeAsync(Func<int, byte[]> message, LdapOperation answer, CancellationToken cancellationToken)
    {
        var id = ++_lastId;
        await SendAsync(message(id), cancellationToken).ConfigureAwait(false);
        var (operation, body) = await ReceiveAsync(id, cancellationToken).ConfigureAwait(false);

        return operation == answer
            ? LdapMessage.ReadResult(body)
            : throw new InvalidDataException($"The change was answered with {operation}.");
    }

    private async Task SignInAsync(KerberosClient client, string controller, string domain, CancellationToken cancellationToken)
    {
        // The long form, with the domain at the end, is one only a domain controller has. The short one could belong
        // to any computer, and in most domains any user may add one: it would then be a directory of their making.
        var context = await client.GetServiceTicket(
            new RequestServiceTicket
            {
                ServicePrincipalName = $"ldap/{controller}/{domain}",
                ApOptions = ApOptions.MutualRequired,
                IncludeSequenceNumber = true,
                CacheTicket = false,
                GssContextFlags = GssContextEstablishmentFlag.GSS_C_MUTUAL_FLAG |
                    GssContextEstablishmentFlag.GSS_C_CONF_FLAG |
                    GssContextEstablishmentFlag.GSS_C_INTEG_FLAG |
                    GssContextEstablishmentFlag.GSS_C_REPLAY_FLAG |
                    GssContextEstablishmentFlag.GSS_C_SEQUENCE_FLAG,
            },
            cancellationToken).ConfigureAwait(false);

        var kerberos = new Oid(KerberosMechanism);
        var token = GssApiToken.Encode(
            new Oid(SpnegoMechanism),
            new NegotiationToken
            {
                InitialToken = new NegTokenInit { MechTypes = [kerberos], MechToken = GssApiToken.Encode(kerberos, context.ApReq) },
            });

        var id = ++_lastId;
        await SendAsync(LdapMessage.Bind(id, "GSS-SPNEGO", token.Span), cancellationToken).ConfigureAwait(false);
        var (operation, body) = await ReceiveAsync(id, cancellationToken).ConfigureAwait(false);

        if (operation != LdapOperation.BindResponse)
        {
            throw new InvalidDataException($"The sign-in was answered with {operation}.");
        }

        var result = LdapMessage.ReadResult(body);

        if (result.Code != LdapResult.Success)
        {
            throw Failed("sign-in", result);
        }

        if (result.ServerCredentials is null)
        {
            throw new InvalidDataException("The domain controller did not prove itself.");
        }

        // Only the real domain controller can make this answer: it needs the key of its own account.
        var answer = SpnegoAnswer.ReadApRep(result.ServerCredentials);
        var key = context.AuthenticateServiceResponse(answer);
        var details = KrbApRep.DecodeApplication(answer).EncryptedPart.Decrypt(
            context.ServiceTicketSessionKey.AsKey(),
            KeyUsage.EncApRepPart,
            data => KrbEncApRepPart.DecodeApplication(data));
        var ours = context.ClientSubSessionKey ?? context.ServiceTicketSessionKey;

        _seal = new SealedMessages(
            new KerberosKey(key),
            fromAcceptor: !key.KeyValue.Span.SequenceEqual(ours.KeyValue.Span),
            firstNumber: context.SequenceNumber ?? 0,
            firstAnswer: details.SequenceNumber);
    }

    private async Task SendAsync(byte[] message, CancellationToken cancellationToken)
    {
        var bytes = message;

        if (_seal is not null)
        {
            var sealed_ = _seal.Seal(message);
            bytes = new byte[4 + sealed_.Length];
            BinaryPrimitives.WriteInt32BigEndian(bytes, sealed_.Length);
            sealed_.CopyTo(bytes, 4);
        }

        await _stream!.WriteAsync(bytes, cancellationToken).AsTask()
            .WaitAsync(OperationTimeout, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(LdapOperation Operation, AsnReader Body)> ReceiveAsync(int id, CancellationToken cancellationToken)
    {
        if (!_pending.TryDequeue(out var message))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(OperationTimeout);

            try
            {
                message = _seal is null
                    ? await ReadOpenAsync(timeout.Token).ConfigureAwait(false)
                    : await ReadSealedAsync(_seal, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("The domain controller stopped answering.");
            }
        }

        try
        {
            var opened = LdapMessage.Open(message);

            // Number 0 is the server's own notice, which it sends before it hangs up.
            return opened.Id == id
                ? (opened.Operation, opened.Body)
                : throw new InvalidDataException("The domain controller answered another question.");
        }
        catch (AsnContentException exception)
        {
            throw new InvalidDataException("The domain controller's answer cannot be read.", exception);
        }
    }

    private async Task<byte[]> ReadOpenAsync(CancellationToken cancellationToken)
    {
        var head = new byte[2];
        await _stream!.ReadExactlyAsync(head, cancellationToken).ConfigureAwait(false);
        var length = (int)head[1];
        byte[] longForm = [];

        if (length > 0x80)
        {
            longForm = new byte[length - 0x80];

            if (longForm.Length > 4)
            {
                throw new InvalidDataException("The answer is too long.");
            }

            await _stream.ReadExactlyAsync(longForm, cancellationToken).ConfigureAwait(false);
            length = longForm.Aggregate(0, (sum, part) => (sum << 8) | part);
        }

        if (head[1] == 0x80 || length is < 0 or > MaxOpenMessage)
        {
            throw new InvalidDataException("The answer is too long.");
        }

        var rest = new byte[length];
        await _stream.ReadExactlyAsync(rest, cancellationToken).ConfigureAwait(false);

        return [.. head, .. longForm, .. rest];
    }

    private async Task<byte[]> ReadSealedAsync(SealedMessages seal, CancellationToken cancellationToken)
    {
        // The blocks carry a stream: one can hold several messages, and a message can go on in the next.
        while (_pending.Count == 0)
        {
            var block = await ReadBlockAsync(seal, cancellationToken).ConfigureAwait(false);
            _partial = [.. _partial, .. block];

            if (_partial.Length > MaxSealedMessage)
            {
                throw new InvalidDataException("The answer is too long.");
            }

            var offset = 0;

            while (LdapMessage.MeasureFirst(_partial.AsSpan(offset)) is { } length)
            {
                _pending.Enqueue(_partial[offset..(offset + length)]);
                offset += length;
            }

            _partial = _partial[offset..];
        }

        return _pending.Dequeue();
    }

    private async Task<byte[]> ReadBlockAsync(SealedMessages seal, CancellationToken cancellationToken)
    {
        var head = new byte[4];
        await _stream!.ReadExactlyAsync(head, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(head);

        if (length is <= 0 or > MaxSealedMessage)
        {
            throw new InvalidDataException("The answer is too long.");
        }

        var token = new byte[length];
        await _stream.ReadExactlyAsync(token, cancellationToken).ConfigureAwait(false);

        return seal.Open(token);
    }
}

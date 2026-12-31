using System.Buffers.Binary;
using Kerberos.NET.Crypto;

namespace Wondarr.ActiveDirectory.Ldap;

/// <summary>
/// Encrypts what goes to the domain controller and decrypts what comes back, with the key the Kerberos sign-in
/// agreed on (RFC 4121, the Kerberos wrap token). It stands in for TLS, which many domains have not set up. A
/// changed, repeated, dropped or reordered message is refused.
/// </summary>
internal sealed class SealedMessages
{
    private const int HeaderLength = 16;
    private const byte SentByAcceptor = 1;
    private const byte Sealed = 2;
    private const byte AcceptorSubkey = 4;
    private const KeyUsage AcceptorSeal = (KeyUsage)22;
    private const KeyUsage InitiatorSeal = (KeyUsage)24;

    private readonly KerberosKey _key;
    private readonly KerberosCryptoTransformer _crypto;
    private readonly byte _subkeyFlag;
    private readonly bool _isAcceptor;
    private long _outgoing;
    private long? _incoming;

    /// <param name="key">The agreed key.</param>
    /// <param name="fromAcceptor">Whether the domain controller chose it.</param>
    /// <param name="firstNumber">The number of the first message out.</param>
    /// <param name="firstAnswer">The number the first message back has to have; without one, any is taken.</param>
    /// <param name="isAcceptor">Whether this is the domain controller's side. Only tests take it.</param>
    public SealedMessages(KerberosKey key, bool fromAcceptor, long firstNumber, long? firstAnswer = null, bool isAcceptor = false)
    {
        _key = key;
        _crypto = CryptoService.CreateTransform(key.EncryptionType)
            ?? throw new DomainException(DomainFailure.WeakEncryption, $"The domain chose {key.EncryptionType}, which is not supported.");
        _subkeyFlag = fromAcceptor ? AcceptorSubkey : (byte)0;
        _outgoing = firstNumber;
        _incoming = firstAnswer - 1;
        _isAcceptor = isAcceptor;
    }

    public byte[] Seal(ReadOnlySpan<byte> message)
    {
        var header = new byte[HeaderLength];
        header[0] = 5;
        header[1] = 4;
        header[2] = (byte)(Sealed | _subkeyFlag | (_isAcceptor ? SentByAcceptor : 0));
        header[3] = 0xFF;
        BinaryPrimitives.WriteInt64BigEndian(header.AsSpan(8), _outgoing++);

        // The header goes in with the message, so the one in front cannot be changed unseen.
        byte[] inner = [.. message, .. header];
        var encrypted = _crypto.Encrypt(inner, _key, _isAcceptor ? AcceptorSeal : InitiatorSeal);

        return [.. header, .. encrypted.Span];
    }

    public byte[] Open(ReadOnlySpan<byte> token)
    {
        if (token.Length <= HeaderLength || token[0] != 5 || token[1] != 4 || token[3] != 0xFF)
        {
            throw new InvalidDataException("The answer is not a sealed message.");
        }

        var expected = (byte)(Sealed | _subkeyFlag | (_isAcceptor ? 0 : SentByAcceptor));

        if (token[2] != expected)
        {
            throw new InvalidDataException("The answer is not encrypted by the domain controller.");
        }

        var extra = BinaryPrimitives.ReadUInt16BigEndian(token[4..]);
        var body = token[HeaderLength..];
        var rotation = BinaryPrimitives.ReadUInt16BigEndian(token[6..]) % body.Length;
        byte[] unrotated = [.. body[rotation..], .. body[..rotation]];
        var inner = _crypto.Decrypt(unrotated, _key, _isAcceptor ? InitiatorSeal : AcceptorSeal).Span;

        if (inner.Length < HeaderLength + extra)
        {
            throw new InvalidDataException("The answer is cut short.");
        }

        // The rotation count is zero in the inner copy; everything else has to agree.
        var copy = inner[^HeaderLength..];

        if (!copy[..6].SequenceEqual(token[..6]) || !copy[8..].SequenceEqual(token[8..HeaderLength]))
        {
            throw new InvalidDataException("The answer was changed on its way.");
        }

        var number = BinaryPrimitives.ReadInt64BigEndian(token[8..]);

        if (_incoming is { } last && number != last + 1)
        {
            throw new InvalidDataException("The answer is out of order.");
        }

        _incoming = number;

        return inner[..^(HeaderLength + extra)].ToArray();
    }
}

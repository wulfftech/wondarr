using System.Net.Sockets;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using Kerberos.NET;
using Kerberos.NET.Client;
using Kerberos.NET.Configuration;
using Kerberos.NET.Credentials;
using Kerberos.NET.Crypto;
using Kerberos.NET.Entities;
using Kerberos.NET.Entities.Pac;
using Kerberos.NET.Transport;
using Wondarr.ActiveDirectory.Ldap;

namespace Wondarr.ActiveDirectory;

/// <summary>
/// The default <see cref="IDomainClient"/>: Kerberos for who somebody is, LDAP for what the directory knows
/// about them. No packages on the host, no certificate on the domain controller, and only AES.
/// </summary>
public sealed class DomainClient : IDomainClient, IDisposable
{
    /// <summary>What marks an account as made by Wondarr, so a new install can take its own back.</summary>
    public const string Marker = "Wondarr sign-in";

    private const int MaxNameAttempts = 9;
    private const int WorkstationAccount = 0x1000;
    private const int DisabledFlag = 0x2;
    private const string AesOnly = "24";

    private const long UserType = 0x30000000;
    private const long ComputerType = 0x30000001;
    private const long SecurityGroupType = 0x10000000;
    private const long LocalSecurityGroupType = 0x20000000;

    /// <summary>How many groups, and how many users, one look through the directory reads.</summary>
    private const int MaxMatches = 500;

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxWork = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxChange = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RememberController = TimeSpan.FromMinutes(10);

    private static readonly EncryptionType[] Aes =
    [
        EncryptionType.AES256_CTS_HMAC_SHA1_96,
        EncryptionType.AES128_CTS_HMAC_SHA1_96,
    ];

    // Kerberos.NET keeps at most eleven connections to a controller and throws on the twelfth; a sign-in uses two.
    private const int MaxAtOnce = 4;

    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(15);

    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _turns = new(MaxAtOnce, MaxAtOnce);
    private readonly TicketReplayValidator _seenTickets = new(logger: null);
    private readonly Lock _gate = new();
    private (DomainTarget Target, string Controller, DateTimeOffset Until)? _controller;
    private (DomainTarget Target, DomainAccount Account, KerberosValidator Validator)? _validator;

    /// <summary>Initialises a new instance of the <see cref="DomainClient"/> class.</summary>
    /// <param name="time">The clock.</param>
    public DomainClient(TimeProvider time) => _time = time;

    /// <inheritdoc />
    public Task<DomainAccount> JoinAsync(
        DomainTarget target,
        DomainAccount admin,
        string computerName,
        IReadOnlyList<string> hosts,
        CancellationToken cancellationToken) =>
        WithDirectoryAsync(
            target,
            admin,
            async directory =>
            {
                CheckNames(computerName, hosts);
                var password = NewPassword();

                if (await FindOwnerAsync(directory, target, hosts, ownAccount: null, cancellationToken).ConfigureAwait(false) is { } earlier)
                {
                    // Wondarr's own account from an earlier install at the same address. It is replaced and not taken
                    // over: whoever made it could have left themselves rights on it, and a new one has none of those.
                    Expect(await directory.DeleteAsync(earlier.Dn, cancellationToken).ConfigureAwait(false), "deletion of the old account");
                }

                var container = await ComputersContainerAsync(directory, target, cancellationToken).ConfigureAwait(false);

                for (var attempt = 1; ; attempt++)
                {
                    var name = Numbered(computerName, attempt);
                    var result = await directory.AddAsync(
                        $"CN={DomainNames.EscapeDnValue(name)},{container}",
                        new Dictionary<string, byte[][]>
                        {
                            ["objectClass"] = Values(["computer"]),
                            ["sAMAccountName"] = Values([name + "$"]),
                            ["userAccountControl"] = Values([WorkstationAccount.ToString(System.Globalization.CultureInfo.InvariantCulture)]),
                            ["dNSHostName"] = Values([$"{name}.{target.Domain}".ToLowerInvariant()]),
                            ["description"] = Values([Marker]),
                            ["servicePrincipalName"] = Values(hosts.Select(Spn)),
                            ["msDS-SupportedEncryptionTypes"] = Values([AesOnly]),
                            ["unicodePwd"] = [PasswordValue(password)],
                        },
                        cancellationToken).ConfigureAwait(false);

                    if (result.Code == LdapResult.AlreadyExists && attempt < MaxNameAttempts)
                    {
                        continue;
                    }

                    ExpectAddress(result, "new account");

                    return new DomainAccount(name + "$", password);
                }
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<TakenAccount> TakeOverAsync(DomainTarget target, DomainAccount account, CancellationToken cancellationToken) =>
        WithControllerAsync(
            target,
            async controller =>
            {
                using var client = CreateClient(target, controller);
                var credential = Credential(target, account);
                await client.Authenticate(credential).ConfigureAwait(false);
                CheckKeys(credential);
                var password = NewPassword();
                var changed = account with { Password = password };

                try
                {
                    await client.ChangePassword(Credential(target, account), password, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    // Refused, or the answer was lost. The library throws a bare Exception for a refusal, so the only
                    // sure way to know which password counts now is to try them.
                    if (await WorksAsync(target, controller, changed).ConfigureAwait(false))
                    {
                        return new TakenAccount(changed, PasswordChanged: true);
                    }

                    if (await WorksAsync(target, controller, account).ConfigureAwait(false))
                    {
                        return new TakenAccount(account, PasswordChanged: false);
                    }

                    throw;
                }

                return new TakenAccount(changed, PasswordChanged: true);
            },
            cancellationToken,
            changes: true);

    /// <inheritdoc />
    public Task SetHostsAsync(
        DomainTarget target,
        DomainAccount admin,
        string accountName,
        IReadOnlyList<string> hosts,
        CancellationToken cancellationToken) =>
        WithDirectoryAsync(
            target,
            admin,
            async directory =>
            {
                CheckNames(accountName.TrimEnd('$'), hosts);
                await FindOwnerAsync(directory, target, hosts, accountName, cancellationToken).ConfigureAwait(false);
                var own = await FindAccountAsync(directory, target, accountName, cancellationToken).ConfigureAwait(false);
                ExpectAddress(await directory.ReplaceAsync(own.Dn, "servicePrincipalName", Values(hosts.Select(Spn)), cancellationToken).ConfigureAwait(false), "address change");

                return true;
            },
            cancellationToken);

    /// <inheritdoc />
    public Task LeaveAsync(DomainTarget target, DomainAccount admin, string accountName, CancellationToken cancellationToken) =>
        WithDirectoryAsync(
            target,
            admin,
            async directory =>
            {
                var own = await FindAccountAsync(directory, target, accountName, cancellationToken).ConfigureAwait(false);
                Expect(await directory.DeleteAsync(own.Dn, cancellationToken).ConfigureAwait(false), "deletion");

                return true;
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<DomainIdentity> IdentifyAsync(DomainTarget target, DomainAccount account, CancellationToken cancellationToken) =>
        WithControllerAsync(
            target,
            async controller =>
            {
                using var client = CreateClient(target, controller);
                var credential = Credential(target, account);
                await client.Authenticate(credential).ConfigureAwait(false);
                CheckKeys(credential);
                var ticket = GetTicketGrantingTicket(client, target);
                var logon = await ProveAsync(client, target, account, ticket, cancellationToken).ConfigureAwait(false);
                await CheckBrowserTicketsAsync(client, account, cancellationToken).ConfigureAwait(false);

                // The name comes with the zero that ends it.
                return new DomainIdentity(logon.UserSid.Value, logon.DomainSid.Value, (logon.DomainName.ToString() ?? string.Empty).TrimEnd('\0'));
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> GetHostsAsync(DomainTarget target, DomainAccount account, CancellationToken cancellationToken) =>
        WithOwnDirectoryAsync(
            target,
            account,
            async directory =>
            {
                var own = await FindAccountAsync(directory, target, account.Name, cancellationToken).ConfigureAwait(false);

                return (IReadOnlyList<string>)[.. own.All("servicePrincipalName")
                    .Select(Encoding.UTF8.GetString)
                    .Where(name => name.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
                    .Select(name => name[5..].ToLowerInvariant())];
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<DomainPrincipal>> FindAsync(
        DomainTarget target,
        DomainAccount account,
        string name,
        CancellationToken cancellationToken) =>
        WithOwnDirectoryAsync(
            target,
            account,
            async directory =>
            {
                var entries = await directory.SearchAsync(
                    DomainNames.BaseDn(target.Domain),
                    LdapScope.Subtree,
                    name.StartsWith("S-1-", StringComparison.Ordinal) && Sid.TryToBytes(name) is { } sid
                        ? LdapFilter.Equal("objectSid", sid)
                        : LdapFilter.Any(
                            LdapFilter.Equal("sAMAccountName", name),
                            LdapFilter.Equal("userPrincipalName", name),
                            LdapFilter.Equal("cn", name)),
                    50,
                    ["objectSid", "sAMAccountName", "sAMAccountType"],
                    cancellationToken).ConfigureAwait(false);

                var found = entries.Select(ReadPrincipal).OfType<DomainPrincipal>().ToList();

                // The account name is unique; the others are only a convenience, so they give way to it.
                return (IReadOnlyList<DomainPrincipal>)(found.Find(principal => principal.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } exact
                    ? [exact]
                    : found);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<DomainMatch>> BrowseAsync(
        DomainTarget target,
        DomainAccount account,
        string text,
        CancellationToken cancellationToken) =>
        WithOwnDirectoryAsync(
            target,
            account,
            async directory =>
            {
                var found = new List<DomainMatch>();

                // Asked for apart, so that a domain with many users still shows its groups.
                foreach (var kind in new[] { LdapFilter.Any(OfType(SecurityGroupType), OfType(LocalSecurityGroupType)), OfType(UserType) })
                {
                    var entries = await directory.SearchAsync(
                        DomainNames.BaseDn(target.Domain),
                        LdapScope.Subtree,
                        text.Length == 0
                            ? kind
                            : LdapFilter.All(
                                kind,
                                LdapFilter.Any(
                                    LdapFilter.Contains("sAMAccountName", text),
                                    LdapFilter.Contains("displayName", text),
                                    LdapFilter.Contains("cn", text))),
                        MaxMatches,
                        ["objectSid", "sAMAccountName", "sAMAccountType", "displayName", "cn", "userAccountControl"],
                        cancellationToken).ConfigureAwait(false);

                    found.AddRange(entries.Select(ReadMatch).OfType<DomainMatch>());
                }

                return (IReadOnlyList<DomainMatch>)found;

                static LdapFilter OfType(long type) =>
                    LdapFilter.Equal("sAMAccountType", type.ToString(System.Globalization.CultureInfo.InvariantCulture));
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<DomainUser?> GetUserAsync(DomainTarget target, DomainAccount account, string sid, CancellationToken cancellationToken) =>
        WithOwnDirectoryAsync(
            target,
            account,
            async directory =>
            {
                var entry = await ReadUserAsync(directory, sid, ["objectSid", "sAMAccountName", "sAMAccountType", "userAccountControl", "accountExpires", "pwdLastSet", "tokenGroups"], cancellationToken).ConfigureAwait(false);

                if (entry is null || ReadPrincipal(entry) is not { Kind: DomainPrincipalKind.User } user || user.Sid != sid)
                {
                    return null;
                }

                // Without these nothing can be said about the user, and "active, in no group" would be a guess.
                if (entry.Number("userAccountControl") is not { } flags || entry.Number("pwdLastSet") is not { } passwordSet || entry.All("tokenGroups").Count == 0)
                {
                    throw new DomainException(DomainFailure.NotAllowed, $"Wondarr's account may not read the groups of {user.Name}.");
                }

                return new DomainUser(
                    sid,
                    user.Name,
                    (flags & DisabledFlag) == 0 && !HasExpired(entry.Number("accountExpires")),
                    passwordSet,
                    entry.All("tokenGroups").Select(value => Sid.Read(value)).ToHashSet(StringComparer.Ordinal));
            },
            cancellationToken);

    /// <inheritdoc />
    public Task CheckHostsAsync(DomainTarget target, DomainAccount account, IReadOnlyList<string> hosts, CancellationToken cancellationToken) =>
        WithOwnDirectoryAsync(
            target,
            account,
            async directory =>
            {
                await FindOwnerAsync(directory, target, hosts, account.Name, cancellationToken).ConfigureAwait(false);

                return true;
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<LockoutPolicy> GetLockoutPolicyAsync(DomainTarget target, DomainAccount account, string sid, CancellationToken cancellationToken) =>
        WithOwnDirectoryAsync(
            target,
            account,
            async directory =>
            {
                var user = await ReadUserAsync(directory, sid, ["msDS-ResultantPSO", "badPwdCount", "badPasswordTime"], cancellationToken).ConfigureAwait(false);

                if (user?.Text("msDS-ResultantPSO") is { Length: > 0 } own)
                {
                    var policies = await directory.SearchAsync(own, LdapScope.Base, LdapFilter.Everything, 1, ["msDS-LockoutThreshold", "msDS-LockoutObservationWindow"], cancellationToken).ConfigureAwait(false);

                    // Only admins may read these by default, so the strictest sensible one is assumed.
                    return WithCount(ReadPolicy(policies, "msDS-LockoutThreshold", "msDS-LockoutObservationWindow") ?? new LockoutPolicy(3, TimeSpan.FromMinutes(30)), user);
                }

                var domain = await directory.SearchAsync(DomainNames.BaseDn(target.Domain), LdapScope.Base, LdapFilter.Everything, 1, ["lockoutThreshold", "lockOutObservationWindow"], cancellationToken).ConfigureAwait(false);

                return WithCount(ReadPolicy(domain, "lockoutThreshold", "lockOutObservationWindow") ?? new LockoutPolicy(3, TimeSpan.FromMinutes(30)), user);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<string> CheckPasswordAsync(DomainTarget target, DomainAccount account, DomainAccount user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);

        // An empty password can mean "do not check" to a directory; it never gets that far.
        if (string.IsNullOrWhiteSpace(user.Name) || string.IsNullOrWhiteSpace(user.Password))
        {
            throw new DomainException(DomainFailure.WrongPassword, "The username or the password is empty.");
        }

        return WithControllerAsync(
            target,
            async controller =>
            {
                using var own = CreateClient(target, controller);
                await AuthenticateSelfAsync(own, target, account).ConfigureAwait(false);
                var ownTicket = GetTicketGrantingTicket(own, target);

                // The domain controller takes the password only as proof that this side knows it; it is never sent.
                using var visitor = CreateClient(target, controller);

                try
                {
                    await visitor.Authenticate(Credential(target, user)).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is SecurityException or CryptographicException)
                {
                    // An account that is set not to need the first proof: the wrong password shows only here.
                    throw new DomainException(DomainFailure.WrongPassword, "The password does not open the domain controller's answer.", exception);
                }

                var logon = await ProveAsync(visitor, target, account, ownTicket, cancellationToken).ConfigureAwait(false);

                return logon.UserSid.Value;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<string> CheckTicketAsync(
        DomainTarget target,
        DomainAccount account,
        ReadOnlyMemory<byte> ticket,
        string host,
        CancellationToken cancellationToken)
    {
        if (ticket.Length < 16 || ticket.Span.StartsWith("NTLMSSP"u8))
        {
            throw new DomainException(DomainFailure.TicketRefused, "The browser offered NTLM, not Kerberos.");
        }

        var validator = await GetValidatorAsync(target, account, cancellationToken).ConfigureAwait(false);

        try
        {
            var opened = await validator.Validate(ticket).ConfigureAwait(false);
            var service = opened.SName?.FullyQualifiedName ?? string.Empty;

            if (!service.Equals(Spn(host), StringComparison.OrdinalIgnoreCase))
            {
                throw new DomainException(DomainFailure.TicketRefused, $"The ticket is for {service}, not for {host}.");
            }

            return ReadLogon(opened, target).UserSid.Value;
        }
        catch (Exception exception) when (exception is not DomainException && !cancellationToken.IsCancellationRequested)
        {
            // Whatever a browser sent, it ends here: the library throws many kinds of exceptions on bad input.
            throw new DomainException(DomainFailure.TicketRefused, "The ticket is not valid: " + exception.GetType().Name, exception);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _seenTickets.Dispose();
        _turns.Dispose();
    }

    /// <summary>The Kerberos name of a web address.</summary>
    internal static string Spn(string host) => "HTTP/" + host.ToLowerInvariant();

    /// <summary><c>WONDARR</c>, <c>WONDARR2</c> and so on, never longer than a computer name may be.</summary>
    internal static string Numbered(string name, int attempt)
    {
        if (attempt == 1)
        {
            return name;
        }

        var number = attempt.ToString(System.Globalization.CultureInfo.InvariantCulture);

        return name[..Math.Min(name.Length, DomainNames.MaxComputerName - number.Length)] + number;
    }

    /// <summary>Puts an exception of the libraries below into the words a caller can act on.</summary>
    internal static DomainException Translate(Exception exception)
    {
        switch (exception)
        {
            case DomainException known:
                return known;
            case AggregateException { InnerException: { } inner }:
                return Translate(inner);
            // The library cancels itself when a controller goes silent; a caller who cancels never gets here.
            case SocketException or TimeoutException or IOException or KerberosTransportException or OperationCanceledException:
                return new DomainException(DomainFailure.Unreachable, "The domain controller did not answer.", exception);
            case KerberosProtocolException { Error: { } error }:
                var failure = error.ErrorCode switch
                {
                    KerberosErrorCode.KDC_ERR_C_PRINCIPAL_UNKNOWN or KerberosErrorCode.KDC_ERR_PREAUTH_FAILED => DomainFailure.WrongPassword,
                    KerberosErrorCode.KDC_ERR_CLIENT_REVOKED or KerberosErrorCode.KDC_ERR_NAME_EXP or KerberosErrorCode.KDC_ERR_POLICY => DomainFailure.AccountUnavailable,
                    KerberosErrorCode.KDC_ERR_KEY_EXPIRED => DomainFailure.PasswordExpired,
                    KerberosErrorCode.KRB_AP_ERR_SKEW => DomainFailure.ClockSkew,
                    KerberosErrorCode.KDC_ERR_ETYPE_NOSUPP => DomainFailure.WeakEncryption,
                    KerberosErrorCode.KDC_ERR_WRONG_REALM => DomainFailure.DomainNotFound,
                    _ => DomainFailure.Unexpected,
                };

                return new DomainException(failure, $"The domain controller answered {error.ErrorCode}.", exception);
            default:
                return new DomainException(DomainFailure.Unexpected, exception.GetType().Name + ": " + exception.Message, exception);
        }
    }

    private static void CheckNames(string computerName, IReadOnlyList<string> hosts)
    {
        if (!DomainNames.IsComputerName(computerName))
        {
            throw new ArgumentException("Not a computer name.", nameof(computerName));
        }

        if (hosts.Count == 0 || !hosts.All(DomainNames.IsDnsName))
        {
            throw new ArgumentException("Not a web address.", nameof(hosts));
        }
    }

    private static byte[][] Values(IEnumerable<string> values) => [.. values.Select(Encoding.UTF8.GetBytes)];

    /// <summary>The directory takes a password as quoted UTF-16, and only over an encrypted connection.</summary>
    private static byte[] PasswordValue(string password) => Encoding.Unicode.GetBytes($"\"{password}\"");

    /// <summary>64 characters with every kind a password rule can ask for; 384 random bits.</summary>
    private static string NewPassword()
    {
        while (true)
        {
            var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));

            if (password.Any(char.IsAsciiDigit) && password.Any(char.IsAsciiLetterUpper) && password.Any(char.IsAsciiLetterLower))
            {
                return password;
            }
        }
    }

    /// <summary>
    /// Whether a refusal is about the web address. Windows gives the number of its error for a name that is not
    /// unique in the forest; Samba names the attribute.
    /// </summary>
    private static bool IsAboutAddress(string message) =>
        message.Contains("21C7", StringComparison.OrdinalIgnoreCase) || message.Contains("servicePrincipalName", StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> WorksAsync(DomainTarget target, string controller, DomainAccount account)
    {
        using var client = CreateClient(target, controller);

        try
        {
            await client.Authenticate(Credential(target, account)).ConfigureAwait(false);

            return true;
        }
        catch (Exception exception) when (Translate(exception).Failure == DomainFailure.WrongPassword)
        {
            return false;
        }
    }

    /// <summary>
    /// Tells a refused web address apart. Somebody who may only add computers may set the addresses that belong to the
    /// computer's own name, and no other: Active Directory answers 0000200B then, and Samba says so.
    /// </summary>
    private static void ExpectAddress(LdapResult result, string operation)
    {
        if (result.Code == LdapResult.ConstraintViolation)
        {
            if (result.Message.Contains("0000200B", StringComparison.OrdinalIgnoreCase) || result.Message.Contains("spn validation", StringComparison.OrdinalIgnoreCase))
            {
                throw new DomainException(DomainFailure.NotAllowed, $"The directory refused the {operation}: {result.Message}");
            }

            if (IsAboutAddress(result.Message))
            {
                throw new DomainException(DomainFailure.AddressTaken, "Another account has this web address.");
            }
        }

        Expect(result, operation);
    }

    private static void Expect(LdapResult result, string operation)
    {
        if (result.Code != LdapResult.Success)
        {
            throw LdapConnection.Failed(operation, result);
        }
    }

    private static KerberosPasswordCredential Credential(DomainTarget target, DomainAccount account) =>
        new(account.Name, account.Password, target.Domain.ToUpperInvariant());

    /// <summary>Signs Wondarr's own account in. A wrong password here is Wondarr's problem, not the visitor's.</summary>
    private static async Task<KerberosPasswordCredential> AuthenticateSelfAsync(KerberosClient client, DomainTarget target, DomainAccount account)
    {
        var credential = Credential(target, account);

        try
        {
            await client.Authenticate(credential).ConfigureAwait(false);

            return credential;
        }
        catch (Exception exception) when (Translate(exception) is { Failure: DomainFailure.WrongPassword or DomainFailure.AccountUnavailable or DomainFailure.PasswordExpired } own)
        {
            throw new DomainException(DomainFailure.NotAllowed, $"The domain no longer accepts Wondarr's account: {own.Message}", exception);
        }
    }

    /// <summary>An account without AES gets tickets Wondarr cannot read, and that are weak.</summary>
    private static void CheckKeys(KerberosPasswordCredential credential)
    {
        if (!credential.Salts.Any(salt => Aes.Contains(salt.Key)))
        {
            throw new DomainException(DomainFailure.WeakEncryption, "Wondarr's account has no AES keys.");
        }
    }

    /// <summary>
    /// The domain controller picks the encryption of a browser's ticket from what the account says it supports,
    /// which can be weaker than the keys it has. So it asks for such a ticket, as a browser would, and looks.
    /// </summary>
    private static async Task CheckBrowserTicketsAsync(KerberosClient client, DomainAccount account, CancellationToken cancellationToken)
    {
        var session = await client.GetServiceTicket(
            new RequestServiceTicket { ServicePrincipalName = account.Name, CacheTicket = false },
            cancellationToken).ConfigureAwait(false);

        if (!Aes.Contains(session.ApReq.Ticket.EncryptedPart.EType))
        {
            throw new DomainException(DomainFailure.WeakEncryption, $"Tickets for Wondarr's account use {session.ApReq.Ticket.EncryptedPart.EType}.");
        }
    }

    private static KerberosClient CreateClient(DomainTarget target, string controller)
    {
        var config = new Krb5Config();
        config.Defaults.DnsLookupKdc = false;
        config.Defaults.AllowWeakCrypto = false;

        // A false domain controller must not talk this side into a weak key it could then crack.
        foreach (var list in new[] { config.Defaults.DefaultTicketEncTypes, config.Defaults.DefaultTgsEncTypes, config.Defaults.PermittedEncryptionTypes })
        {
            list.Clear();

            foreach (var type in Aes)
            {
                list.Add(type);
            }
        }

        var client = new KerberosClient(config, logger: null)
        {
            CacheInMemory = true,
            RenewTickets = false,
            MaximumRetries = 1,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            SendTimeout = TimeSpan.FromSeconds(8),
            ReceiveTimeout = TimeSpan.FromSeconds(8),
        };
        client.PinKdc(target.Domain.ToUpperInvariant(), controller);

        return client;
    }

    private static KerberosClientCacheEntry GetTicketGrantingTicket(KerberosClient client, DomainTarget target) =>
        client.Cache.GetCacheItem<KerberosClientCacheEntry>($"krbtgt/{target.Domain.ToUpperInvariant()}");

    /// <summary>
    /// Gets a ticket from the signed-in <paramref name="client"/> to Wondarr's own account, sealed under the key
    /// of Wondarr's own sign-in. Only the real domain controller has that key, so a false one that says "the
    /// password is right" is caught here. The ticket also says who the client is.
    /// </summary>
    private static async Task<PacLogonInfo> ProveAsync(
        KerberosClient client,
        DomainTarget target,
        DomainAccount account,
        KerberosClientCacheEntry ownTicket,
        CancellationToken cancellationToken)
    {
        var session = await client.GetServiceTicket(
            new RequestServiceTicket
            {
                ServicePrincipalName = account.Name,
                UserToUserTicket = ownTicket.KdcResponse.Ticket,
                CacheTicket = false,
            },
            cancellationToken).ConfigureAwait(false);

        try
        {
            var opened = new DecryptedKrbApReq(session.ApReq, MessageType.KRB_AP_REQ);
            opened.Decrypt(new KerberosKey(ownTicket.SessionKey));
            opened.Validate(ValidationActions.ClientPrincipalIdentifier | ValidationActions.Realm | ValidationActions.StartTime | ValidationActions.EndTime | ValidationActions.TokenWindow);

            return ReadLogon(opened, target);
        }
        catch (Exception exception) when (exception is SecurityException or CryptographicException)
        {
            throw new DomainException(DomainFailure.Unexpected, "The domain controller could not prove itself.", exception);
        }
    }

    /// <summary>The part of a ticket in which the domain controller says who its owner is.</summary>
    private static PacLogonInfo ReadLogon(DecryptedKrbApReq opened, DomainTarget target)
    {
        if (!string.Equals(opened.Ticket.CRealm, target.Domain, StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainException(DomainFailure.TicketRefused, $"The ticket is from {opened.Ticket.CRealm}.");
        }

        var data = (opened.Ticket.AuthorizationData ?? [])
            .SelectMany(item => item.Type == AuthorizationDataType.AdIfRelevant ? item.DecodeAdIfRelevant() : [item])
            .FirstOrDefault(item => item.Type == AuthorizationDataType.AdWin2kPac)
            ?? throw new DomainException(DomainFailure.TicketRefused, "The ticket does not say who its owner is.");

        return new PrivilegedAttributeCertificate(new KrbAuthorizationData { Type = AuthorizationDataType.AdWin2kPac, Data = data.Data }).LogonInfo;
    }

    private static DomainPrincipal? ReadPrincipal(LdapEntry entry)
    {
        if (entry.Bytes("objectSid") is not { } sid || entry.Text("sAMAccountName") is not { } name)
        {
            return null;
        }

        // Computers, distribution lists and trusts have other types and never count.
        return entry.Number("sAMAccountType") switch
        {
            UserType => new DomainPrincipal(Sid.Read(sid), name, DomainPrincipalKind.User),
            SecurityGroupType or LocalSecurityGroupType => new DomainPrincipal(Sid.Read(sid), name, DomainPrincipalKind.Group),
            _ => null,
        };
    }

    /// <summary>What a list shows of an object. A disabled user cannot sign in, so there is no use in picking one.</summary>
    private static DomainMatch? ReadMatch(LdapEntry entry)
    {
        if (ReadPrincipal(entry) is not { } principal || ((entry.Number("userAccountControl") ?? 0) & DisabledFlag) != 0)
        {
            return null;
        }

        var fullName = entry.Text("displayName") ?? entry.Text("cn");

        return new DomainMatch(
            principal.Sid,
            principal.Name,
            string.Equals(fullName, principal.Name, StringComparison.OrdinalIgnoreCase) ? null : fullName,
            principal.Kind);
    }

    private static LockoutPolicy? ReadPolicy(IReadOnlyList<LdapEntry> entries, string threshold, string window)
    {
        if (entries.Count == 0 || entries[0].Number(threshold) is not { } count)
        {
            return null;
        }

        // Intervals are stored as negative counts of 100 nanoseconds.
        var ticks = Math.Abs(Math.Max(entries[0].Number(window) ?? 0, -TimeSpan.TicksPerDay));

        return new LockoutPolicy((int)Math.Clamp(count, 0, 999), ticks == 0 ? TimeSpan.FromMinutes(30) : TimeSpan.FromTicks(ticks));
    }

    private static async Task<LdapEntry?> ReadUserAsync(LdapConnection directory, string sid, string[] attributes, CancellationToken cancellationToken)
    {
        // Checks the form as well: the identifier goes into the question's address.
        Sid.ToBytes(sid);

        var entries = await directory
            .SearchAsync($"<SID={sid}>", LdapScope.Base, LdapFilter.Everything, 1, attributes, cancellationToken)
            .ConfigureAwait(false);

        return entries.Count == 1 ? entries[0] : null;
    }

    private static async Task<LdapEntry> FindAccountAsync(LdapConnection directory, DomainTarget target, string name, CancellationToken cancellationToken)
    {
        var entries = await directory.SearchAsync(
            DomainNames.BaseDn(target.Domain),
            LdapScope.Subtree,
            LdapFilter.Equal("sAMAccountName", name),
            2,
            ["sAMAccountName", "servicePrincipalName", "description"],
            cancellationToken).ConfigureAwait(false);

        return entries.Count == 1
            ? entries[0]
            : throw new DomainException(DomainFailure.NotAllowed, $"The account {name} is not in the directory.");
    }

    /// <summary>
    /// Refuses an address that belongs to a machine or another account: registering it here too would break
    /// signing in to that one. Returns Wondarr's own account from an earlier join, if that is what has it.
    /// </summary>
    private static async Task<LdapEntry?> FindOwnerAsync(
        LdapConnection directory,
        DomainTarget target,
        IReadOnlyList<string> hosts,
        string? ownAccount,
        CancellationToken cancellationToken)
    {
        LdapEntry? earlier = null;

        foreach (var host in hosts)
        {
            var owners = await directory.SearchAsync(
                DomainNames.BaseDn(target.Domain),
                LdapScope.Subtree,
                LdapFilter.Any(
                    LdapFilter.Equal("servicePrincipalName", Spn(host)),
                    LdapFilter.Equal("servicePrincipalName", "HOST/" + host),
                    LdapFilter.Equal("dNSHostName", host)),
                5,
                ["sAMAccountName", "sAMAccountType", "description"],
                cancellationToken).ConfigureAwait(false);

            foreach (var owner in owners)
            {
                var name = owner.Text("sAMAccountName");

                if (ownAccount is not null && string.Equals(name, ownAccount, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (ownAccount is null &&
                    owner.Text("description") == Marker &&
                    owner.Number("sAMAccountType") == ComputerType &&
                    (earlier is null || earlier.Dn == owner.Dn))
                {
                    earlier = owner;
                    continue;
                }

                throw new DomainException(DomainFailure.AddressTaken, $"{host} belongs to {name}.");
            }
        }

        return earlier;
    }

    /// <summary>Where new computers go. An admin can have moved that away from the usual place.</summary>
    private static async Task<string> ComputersContainerAsync(LdapConnection directory, DomainTarget target, CancellationToken cancellationToken)
    {
        var root = DomainNames.BaseDn(target.Domain);
        var entries = await directory
            .SearchAsync($"<WKGUID=aa312825768811d1aded00c04fd8d5cd,{root}>", LdapScope.Base, LdapFilter.Everything, 1, ["distinguishedName"], cancellationToken)
            .ConfigureAwait(false);

        return entries.Count == 1 ? entries[0].Dn : "CN=Computers," + root;
    }

    private bool HasExpired(long? accountExpires) =>
        accountExpires is > 0 and < long.MaxValue &&
        accountExpires < DateTime.MaxValue.ToFileTimeUtc() &&
        DateTimeOffset.FromFileTime(accountExpires.Value) < _time.GetUtcNow();

    /// <summary>
    /// Adds the wrong passwords the domain has counted. Each controller keeps a count of its own, so this can be too
    /// low, and Wondarr's own count is kept as well.
    /// </summary>
    private LockoutPolicy WithCount(LockoutPolicy policy, LdapEntry? user)
    {
        var count = user?.Number("badPwdCount") ?? 0;
        var last = user?.Number("badPasswordTime") ?? 0;

        // The count stays in the directory after the window has passed, until the next password is typed.
        return count > 0 && last > 0 && last < DateTime.MaxValue.ToFileTimeUtc() && _time.GetUtcNow() - DateTimeOffset.FromFileTime(last) < policy.Window
            ? policy with { AlreadyWrong = (int)Math.Min(count, 999) }
            : policy;
    }

    /// <summary>
    /// The keys that open tickets for Wondarr's account. Made once: the domain controller names the salts, and a
    /// joined computer's cannot be worked out here. One list of seen tickets serves all of them.
    /// </summary>
    private async Task<KerberosValidator> GetValidatorAsync(DomainTarget target, DomainAccount account, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_validator is { } known && known.Target == target && known.Account == account)
            {
                return known.Validator;
            }
        }

        var keys = await WithControllerAsync(
            target,
            async controller =>
            {
                using var client = CreateClient(target, controller);
                var credential = await AuthenticateSelfAsync(client, target, account).ConfigureAwait(false);
                CheckKeys(credential);
                var name = new PrincipalName(PrincipalNameType.NT_PRINCIPAL, target.Domain.ToUpperInvariant(), [account.Name]);

                return new KeyTable([.. credential.Salts
                    .Where(salt => Aes.Contains(salt.Key))
                    .Select(salt => new KerberosKey(account.Password, name, salt: salt.Value, etype: salt.Key, saltType: SaltType.ActiveDirectoryUser))]);
            },
            cancellationToken).ConfigureAwait(false);

        var validator = new KerberosValidator(keys, logger: null, _seenTickets);

        lock (_gate)
        {
            _validator = (target, account, validator);
        }

        return validator;
    }

    /// <summary>Opens the directory as an admin whose login was typed, to change something.</summary>
    private Task<T> WithDirectoryAsync<T>(
        DomainTarget target,
        DomainAccount admin,
        Func<LdapConnection, Task<T>> work,
        CancellationToken cancellationToken) =>
        WithControllerAsync(
            target,
            async controller =>
            {
                using var client = CreateClient(target, controller);
                await client.Authenticate(Credential(target, admin)).ConfigureAwait(false);
                using var directory = await LdapConnection.OpenAsync(client, controller, target.Domain, cancellationToken).ConfigureAwait(false);

                return await work(directory).ConfigureAwait(false);
            },
            cancellationToken,
            changes: true);

    /// <summary>Opens the directory as Wondarr's own account.</summary>
    private Task<T> WithOwnDirectoryAsync<T>(
        DomainTarget target,
        DomainAccount account,
        Func<LdapConnection, Task<T>> work,
        CancellationToken cancellationToken) =>
        WithControllerAsync(
            target,
            async controller =>
            {
                using var client = CreateClient(target, controller);
                await AuthenticateSelfAsync(client, target, account).ConfigureAwait(false);
                using var directory = await LdapConnection.OpenAsync(client, controller, target.Domain, cancellationToken).ConfigureAwait(false);

                return await work(directory).ConfigureAwait(false);
            },
            cancellationToken);

    /// <summary>
    /// Runs <paramref name="work"/> against a domain controller, and against the next one when the first does not
    /// answer. The one that worked is kept: a new account takes a while to reach the others.
    /// </summary>
    /// <param name="target">The domain.</param>
    /// <param name="work">What to do.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <param name="changes">
    /// Whether the work changes the domain. That is never repeated on another controller: when only the answer
    /// was lost, the second one would find the change made.
    /// </param>
    private async Task<T> WithControllerAsync<T>(
        DomainTarget target,
        Func<string, Task<T>> work,
        CancellationToken cancellationToken,
        bool changes = false)
    {
        if (!await _turns.WaitAsync(MaxWait, cancellationToken).ConfigureAwait(false))
        {
            throw new DomainException(DomainFailure.Unreachable, "Too many domain checks are waiting.");
        }

        try
        {
            return await TryControllersAsync(target, work, changes, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _turns.Release();
        }
    }

    private async Task<T> TryControllersAsync<T>(DomainTarget target, Func<string, Task<T>> work, bool changes, CancellationToken cancellationToken)
    {
        DomainException? last = null;

        foreach (var controller in await ControllersAsync(target, cancellationToken).ConfigureAwait(false))
        {
            var started = false;

            try
            {
                await ProbeAsync(controller, cancellationToken).ConfigureAwait(false);
                started = true;

                // Not every call of the library can be cancelled, so a controller that goes silent is left behind.
                // A change gets longer: leaving it would lose the password it may have set.
                var result = await work(controller).WaitAsync(changes ? MaxChange : MaxWork, cancellationToken).ConfigureAwait(false);

                lock (_gate)
                {
                    _controller = (target, controller, _time.GetUtcNow() + RememberController);
                }

                return result;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                last = Translate(exception);

                if (last.Failure != DomainFailure.Unreachable || (started && changes))
                {
                    throw last;
                }
            }
        }

        throw last ?? new DomainException(DomainFailure.DomainNotFound, $"DNS names no domain controller for {target.Domain}.");
    }

    private async Task<IReadOnlyList<string>> ControllersAsync(DomainTarget target, CancellationToken cancellationToken)
    {
        if (target.Controller is { Length: > 0 } chosen)
        {
            return [chosen];
        }

        string? known = null;

        lock (_gate)
        {
            if (_controller is { } kept && kept.Target == target && kept.Until > _time.GetUtcNow())
            {
                known = kept.Controller;
            }
        }

        IReadOnlyList<SrvRecord> records;

        try
        {
            records = await SrvLookup.FindAsync($"_ldap._tcp.dc._msdcs.{target.Domain}", cancellationToken).ConfigureAwait(false);
        }
        catch (DomainException) when (known is not null)
        {
            return [known];
        }

        var found = records.Select(record => record.Host.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Take(8);

        return known is null ? [.. found] : [known, .. found.Where(host => host != known)];
    }

    /// <summary>A quick look whether anybody is there, so a controller that is off costs two seconds and not a minute.</summary>
    private static async Task ProbeAsync(string controller, CancellationToken cancellationToken)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(controller, 88, cancellationToken).AsTask().WaitAsync(ProbeTimeout, cancellationToken).ConfigureAwait(false);
    }
}

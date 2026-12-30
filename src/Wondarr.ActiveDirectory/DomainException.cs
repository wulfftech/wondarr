namespace Wondarr.ActiveDirectory;

/// <summary>What went wrong with the domain, for a caller that has to say it to a person.</summary>
public enum DomainFailure
{
    /// <summary>Anything without a better name; the message has the detail.</summary>
    Unexpected,

    /// <summary>DNS knows no domain controller for the name.</summary>
    DomainNotFound,

    /// <summary>No domain controller answered.</summary>
    Unreachable,

    /// <summary>The username or the password is wrong.</summary>
    WrongPassword,

    /// <summary>The account is disabled, expired or locked.</summary>
    AccountUnavailable,

    /// <summary>The password has expired or has to be changed first.</summary>
    PasswordExpired,

    /// <summary>The clocks are more than five minutes apart.</summary>
    ClockSkew,

    /// <summary>The account may not do this.</summary>
    NotAllowed,

    /// <summary>An account of this name exists.</summary>
    NameTaken,

    /// <summary>Another account owns the web address.</summary>
    AddressTaken,

    /// <summary>The domain's password rules refused the password.</summary>
    PasswordRefused,

    /// <summary>The sign-in ticket is not valid here.</summary>
    TicketRefused,

    /// <summary>The account Wondarr uses has no AES keys, so its tickets cannot be read.</summary>
    WeakEncryption,
}

/// <summary>A domain operation that failed. The message never contains a password or a ticket.</summary>
public sealed class DomainException : Exception
{
    /// <summary>Initialises a new instance of the <see cref="DomainException"/> class.</summary>
    /// <param name="failure">What went wrong.</param>
    /// <param name="message">The detail, for the log.</param>
    /// <param name="inner">The cause.</param>
    public DomainException(DomainFailure failure, string message, Exception? inner = null)
        : base(message, inner) => Failure = failure;

    /// <summary>What went wrong.</summary>
    public DomainFailure Failure { get; }
}

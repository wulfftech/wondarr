using System.Security.Cryptography;

namespace Wondarr.Core.Authentication;

/// <summary>A password as it is stored: only what is needed to check it.</summary>
/// <param name="Salt">Base64 of the random salt.</param>
/// <param name="Hash">Base64 of the PBKDF2 hash.</param>
/// <param name="Iterations">The rounds the hash was made with.</param>
public sealed record PasswordHash(string Salt, string Hash, int Iterations);

/// <summary>Makes and checks password hashes. Slow on purpose.</summary>
public interface IPasswordHasher
{
    /// <summary>Hashes a password with a new salt.</summary>
    /// <param name="password">The password.</param>
    PasswordHash Create(string password);

    /// <summary>
    /// Checks a password. Without a stored hash it does the same work and answers <see langword="false"/>, so the
    /// time it takes does not tell whether a user exists.
    /// </summary>
    /// <param name="password">The password as typed.</param>
    /// <param name="stored">What is stored, or <see langword="null"/> when there is nobody to check against.</param>
    bool Verify(string password, PasswordHash? stored);
}

/// <inheritdoc />
public sealed class PasswordHasher : IPasswordHasher
{
    private const int SaltSize = 16;
    private const int HashSize = 32;
    private const int Iterations = 210_000;

    private static readonly byte[] DummySalt = new byte[SaltSize];
    private static readonly byte[] DummyHash = new byte[HashSize];

    /// <inheritdoc />
    public PasswordHash Create(string password)
    {
        ArgumentNullException.ThrowIfNull(password);

        var salt = RandomNumberGenerator.GetBytes(SaltSize);

        return new PasswordHash(Convert.ToBase64String(salt), Convert.ToBase64String(Compute(password, salt, Iterations)), Iterations);
    }

    /// <inheritdoc />
    public bool Verify(string password, PasswordHash? stored)
    {
        ArgumentNullException.ThrowIfNull(password);

        var salt = stored is null ? DummySalt : Convert.FromBase64String(stored.Salt);
        var expected = stored is null ? DummyHash : Convert.FromBase64String(stored.Hash);
        var matches = CryptographicOperations.FixedTimeEquals(Compute(password, salt, stored?.Iterations ?? Iterations), expected);

        return stored is not null && matches;
    }

    private static byte[] Compute(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA512, HashSize);
}

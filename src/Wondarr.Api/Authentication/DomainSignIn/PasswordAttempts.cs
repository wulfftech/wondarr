using Wondarr.ActiveDirectory;

namespace Wondarr.Api.Authentication.DomainSignIn;

/// <summary>
/// Counts wrong passwords per domain account, so that nobody can lock somebody else out of the whole domain by
/// guessing on Wondarr's login page. It stops one try before the domain would lock the account.
/// </summary>
public sealed class PasswordAttempts
{
    /// <summary>The tries where the domain itself sets no limit.</summary>
    public const int WithoutLimit = 10;

    private const int MaxAccounts = 10_000;

    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<DateTimeOffset>> _failures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Initialises a new instance of the <see cref="PasswordAttempts"/> class.</summary>
    /// <param name="time">The clock.</param>
    public PasswordAttempts(TimeProvider time) => _time = time;

    /// <summary>
    /// Takes one try for <paramref name="account"/>, or says how long to wait. The try counts as wrong at once, so
    /// many at the same moment cannot slip past; <see cref="Forgive"/> or <see cref="GiveBack"/> undo that.
    /// </summary>
    /// <param name="account">The account's identifier.</param>
    /// <param name="policy">When the domain locks it.</param>
    /// <returns><see langword="null"/> when the password may be tried.</returns>
    public TimeSpan? Take(string account, LockoutPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        var limit = policy.Threshold == 0 ? WithoutLimit : Math.Max(1, policy.Threshold - 1);
        var now = _time.GetUtcNow();

        lock (_gate)
        {
            if (!_failures.TryGetValue(account, out var tries))
            {
                if (_failures.Count >= MaxAccounts)
                {
                    Forget(now);
                }

                _failures[account] = tries = [];
            }

            tries.RemoveAll(at => now - at >= policy.Window);

            if (tries.Count >= limit)
            {
                return tries[0] + policy.Window - now;
            }

            tries.Add(now);

            return null;
        }
    }

    /// <summary>The password was right: the domain has forgotten the wrong ones too.</summary>
    /// <param name="account">The account's identifier.</param>
    public void Forgive(string account)
    {
        lock (_gate)
        {
            _failures.Remove(account);
        }
    }

    /// <summary>The password was never tried, because the domain did not answer.</summary>
    /// <param name="account">The account's identifier.</param>
    public void GiveBack(string account)
    {
        lock (_gate)
        {
            if (_failures.TryGetValue(account, out var tries) && tries.Count > 0)
            {
                tries.RemoveAt(tries.Count - 1);
            }
        }
    }

    private void Forget(DateTimeOffset now)
    {
        foreach (var old in _failures.Where(entry => entry.Value.Count == 0 || now - entry.Value[^1] > TimeSpan.FromHours(1)).Select(entry => entry.Key).ToList())
        {
            _failures.Remove(old);
        }
    }
}

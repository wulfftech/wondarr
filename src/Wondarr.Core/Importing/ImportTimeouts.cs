using System.Collections.Concurrent;

namespace Wondarr.Core.Importing;

/// <summary>
/// How many times each import has been put off because a media tool ran out of time on its file. Held in
/// memory: a restart starts the count again, which costs a few more tries.
/// </summary>
public sealed class ImportTimeouts
{
    /// <summary>
    /// How many times an import is deferred for it before it fails. At the import's 15-minute delay that is
    /// an hour, long enough for a busy disk to be free again.
    /// </summary>
    public const int MaxDeferrals = 4;

    private readonly ConcurrentDictionary<long, int> _counts = new();

    /// <summary>Counts one more timeout of a queue item.</summary>
    /// <param name="queueItemId">The item whose file could not be checked.</param>
    /// <returns>How many times that has now happened.</returns>
    public int Count(long queueItemId) => _counts.AddOrUpdate(queueItemId, 1, (_, count) => count + 1);

    /// <summary>Forgets an item's count, once the item has been decided.</summary>
    /// <param name="queueItemId">The item.</param>
    public void Forget(long queueItemId) => _counts.TryRemove(queueItemId, out _);
}

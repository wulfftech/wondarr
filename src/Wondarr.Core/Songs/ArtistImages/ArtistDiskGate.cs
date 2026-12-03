namespace Wondarr.Core.Songs.ArtistImages;

/// <summary>
/// Limits how many searches of the music folders run at once across the whole app. A search on a dead network
/// share can hang its thread for a long time; a caller that gives up does not free the thread, so the slot is
/// held until the work itself ends and a page of posters cannot pile up threads without bound.
/// </summary>
public sealed class ArtistDiskGate : IDisposable
{
    /// <summary>How many searches may run at once.</summary>
    public const int DefaultLimit = 4;

    private readonly SemaphoreSlim _slots;

    /// <summary>Initialises a new instance of the <see cref="ArtistDiskGate"/> class.</summary>
    /// <param name="limit">How many searches may run at once.</param>
    public ArtistDiskGate(int limit = DefaultLimit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        _slots = new SemaphoreSlim(limit, limit);
    }

    /// <inheritdoc />
    public void Dispose() => _slots.Dispose();

    /// <summary>
    /// Runs <paramref name="work"/> on a pool thread once a slot is free.
    /// </summary>
    /// <typeparam name="T">The result type.</typeparam>
    /// <param name="work">The disk work.</param>
    /// <param name="slotWait">How long to wait for a free slot.</param>
    /// <param name="runWait">How long to wait for the work to finish once it has started.</param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>The result, or <see langword="null"/> when no slot came free or the work was too slow.</returns>
    internal async Task<T?> RunAsync<T>(
        Func<T?> work,
        TimeSpan slotWait,
        TimeSpan runWait,
        CancellationToken cancellationToken)
        where T : class
    {
        if (!await _slots.WaitAsync(slotWait, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        Task<T?> running;

        try
        {
            // The slot is given back when the thread really ends, not when the caller stops waiting.
            running = Task.Run(
                () =>
                {
                    try
                    {
                        return work();
                    }
                    finally
                    {
                        _slots.Release();
                    }
                },
                CancellationToken.None);
        }
        catch
        {
            _slots.Release();

            throw;
        }

        try
        {
            return await running.WaitAsync(runWait, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Left to finish on its own; the slot stays taken until it does.
            _ = running.ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);

            return null;
        }
    }
}

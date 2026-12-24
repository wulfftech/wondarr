namespace Wondarr.Core.Metadata.Http;

/// <summary>
/// Hands out evenly spaced start slots so that callers of one host never exceed
/// <c>1 / minInterval</c> requests per second, however many callers there are and whichever
/// <see cref="HttpClient"/> they came from.
/// </summary>
/// <remarks>
/// A slot is reserved the moment <see cref="WaitAsync"/> is called, not when the delay elapses, so
/// N concurrent callers start at t, t + minInterval, t + 2·minInterval … A caller that cancels its
/// wait gives its slot back, and the next new caller may take it. The wait itself goes
/// through <see cref="TimeProvider"/>, so tests drive it with <c>FakeTimeProvider</c>.
/// </remarks>
public sealed class RequestSpacingGate
{
    private readonly TimeSpan _minInterval;
    private readonly TimeProvider _timeProvider;
    private readonly object _sync = new();

    // The slots of the callers still waiting, in order. A cancelled one leaves a gap.
    private readonly List<DateTimeOffset> _queued = [];

    // The earliest start that keeps the spacing from the requests that have already gone out.
    private DateTimeOffset _freeAfterStarted = DateTimeOffset.MinValue;
    private DateTimeOffset _cooldownUntil = DateTimeOffset.MinValue;

    /// <summary>Initialises a new instance of the <see cref="RequestSpacingGate"/> class.</summary>
    /// <param name="minInterval">Minimum distance between two request starts.</param>
    /// <param name="timeProvider">The clock the gate reads and delays with.</param>
    public RequestSpacingGate(TimeSpan minInterval, TimeProvider timeProvider)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(minInterval, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _minInterval = minInterval;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Returns when the caller's slot has arrived. The first caller at any moment returns
    /// immediately; later ones wait until their slot.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait and gives the slot back.</param>
    public ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now;
        TimeSpan delay;

        lock (_sync)
        {
            now = _timeProvider.GetUtcNow();

            var slot = NextSlot(now);
            delay = slot - now;

            if (delay > TimeSpan.Zero)
            {
                Queue(slot);
            }
            else
            {
                _freeAfterStarted = slot + _minInterval;
            }
        }

        return delay > TimeSpan.Zero
            ? new ValueTask(WaitUntilAsync(now + delay, cancellationToken))
            : ValueTask.CompletedTask;
    }

    /// <summary>Gets the gate's clock reading, which a <c>Retry-After</c> date is measured against.</summary>
    public DateTimeOffset UtcNow => _timeProvider.GetUtcNow();

    /// <summary>
    /// How much longer the host has asked to be left alone (a <c>Retry-After</c>), or zero. Every
    /// caller of the host shares it, whichever client it came from.
    /// </summary>
    public TimeSpan Cooldown
    {
        get
        {
            lock (_sync)
            {
                var remaining = _cooldownUntil - _timeProvider.GetUtcNow();

                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }
    }

    /// <summary>
    /// Holds every later caller back until <paramref name="until"/>. Never shortens a cooldown that
    /// is already longer.
    /// </summary>
    /// <param name="until">The moment the host may be asked again.</param>
    public void DelayUntil(DateTimeOffset until)
    {
        lock (_sync)
        {
            if (until > _cooldownUntil)
            {
                _cooldownUntil = until;
            }
        }
    }

    /// <summary>
    /// Waits until the clock reaches <paramref name="slot"/>, then checks that no <c>Retry-After</c>
    /// cooldown was set while it waited. A waiter queued before the cooldown began would otherwise go out
    /// inside it; it takes a fresh slot after the cooldown instead, so the spacing still holds. Timers run
    /// on the millisecond tick count, which on Windows advances in ~15.6 ms steps, so a delay can end up
    /// to one step early by the precise clock; check again and wait out the remainder rather than start
    /// early.
    /// </summary>
    private async Task WaitUntilAsync(DateTimeOffset slot, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var remaining = slot - _timeProvider.GetUtcNow();
                while (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining, _timeProvider, cancellationToken).ConfigureAwait(false);
                    remaining = slot - _timeProvider.GetUtcNow();
                }

                lock (_sync)
                {
                    var now = _timeProvider.GetUtcNow();
                    _queued.Remove(slot);

                    if (_cooldownUntil <= now)
                    {
                        // Measured from now: a waiter woken late must not be followed too closely.
                        if (now + _minInterval > _freeAfterStarted)
                        {
                            _freeAfterStarted = now + _minInterval;
                        }

                        return;
                    }

                    slot = NextSlot(now);
                    Queue(slot);
                }
            }
        }
        catch (OperationCanceledException)
        {
            lock (_sync)
            {
                _queued.Remove(slot);
            }

            throw;
        }
    }

    /// <summary>
    /// The earliest start that is outside the cooldown and a full interval away from every request that
    /// has gone out or is waiting to. Called under the lock.
    /// </summary>
    private DateTimeOffset NextSlot(DateTimeOffset now)
    {
        var slot = now > _freeAfterStarted ? now : _freeAfterStarted;
        if (slot < _cooldownUntil)
        {
            slot = _cooldownUntil;
        }

        foreach (var queued in _queued)
        {
            if (slot + _minInterval <= queued)
            {
                break;
            }

            if (queued + _minInterval > slot)
            {
                slot = queued + _minInterval;
            }
        }

        return slot;
    }

    private void Queue(DateTimeOffset slot)
    {
        var index = _queued.BinarySearch(slot);
        _queued.Insert(index < 0 ? ~index : index, slot);
    }
}

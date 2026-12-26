using System.Collections.Concurrent;
using Wondarr.Core.Messaging;

namespace Wondarr.Core.Requests;

/// <summary>
/// Raises <see cref="MusicRequestSubmittedEvent"/> for a request that waits, at most
/// <see cref="PerWindow"/> times per requester and <see cref="Window"/>. Cancelling a request gives its songs
/// back, so the weekly limit alone would let somebody who asks and cancels in a loop notify the owner without
/// end. A request past the cap still waits on the Requests page and counts in the navigation.
/// </summary>
public sealed class RequestNotifier
{
    /// <summary>How many of one requester's requests are announced in a window.</summary>
    public const int PerWindow = 5;

    /// <summary>The window.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(1);

    private readonly IEventAggregator _events;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<long, Queue<DateTimeOffset>> _sent = new();

    /// <summary>Initialises a new instance of the <see cref="RequestNotifier"/> class.</summary>
    /// <param name="events">Where the event goes.</param>
    /// <param name="time">The clock.</param>
    public RequestNotifier(IEventAggregator events, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(time);

        _events = events;
        _time = time;
    }

    /// <summary>Announces a waiting request, unless its requester has had their share for now.</summary>
    /// <param name="requesterId">Who asked.</param>
    /// <param name="requestId">The request.</param>
    public Task SubmittedAsync(long requesterId, long requestId)
    {
        var now = _time.GetUtcNow();
        var sent = _sent.GetOrAdd(requesterId, _ => new Queue<DateTimeOffset>());

        lock (sent)
        {
            while (sent.TryPeek(out var oldest) && now - oldest >= Window)
            {
                sent.Dequeue();
            }

            if (sent.Count >= PerWindow)
            {
                return Task.CompletedTask;
            }

            sent.Enqueue(now);
        }

        // Not the caller's token: the request is made whether or not anybody is still waiting for the answer.
        return _events.PublishAsync(new MusicRequestSubmittedEvent(requestId), CancellationToken.None);
    }
}

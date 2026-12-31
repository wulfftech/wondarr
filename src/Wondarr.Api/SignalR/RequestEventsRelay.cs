using Wondarr.Core.Domain;
using Wondarr.Core.Messaging;
using Wondarr.Core.Requests;

namespace Wondarr.Api.SignalR;

/// <summary>Broadcasts <c>request</c>/<c>updated</c> when a request changes, so an open Requests page and the badge refetch.</summary>
public sealed class RequestEventsRelay : IHandle<MusicRequestsChangedEvent>
{
    private readonly SignalRBroadcaster _broadcaster;

    /// <summary>Initialises a new instance of the <see cref="RequestEventsRelay"/> class.</summary>
    /// <param name="broadcaster">Pushes to the events hub.</param>
    public RequestEventsRelay(SignalRBroadcaster broadcaster)
    {
        ArgumentNullException.ThrowIfNull(broadcaster);

        _broadcaster = broadcaster;
    }

    // It holds nothing, so somebody who may only read hears that their own request may have changed too.
    /// <inheritdoc />
    public Task HandleAsync(MusicRequestsChangedEvent message, CancellationToken cancellationToken) =>
        _broadcaster.BroadcastAsync(AccessLevel.Read, SignalRMessageNames.Request, "updated", new { }, cancellationToken);
}

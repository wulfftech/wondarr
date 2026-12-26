using Wondarr.Core.Messaging;

namespace Wondarr.Core.Requests;

/// <summary>A request is waiting for the owner. Automatic approvals raise nothing.</summary>
/// <param name="RequestId">The request.</param>
public sealed record MusicRequestSubmittedEvent(long RequestId) : IEvent;

/// <summary>A request was made, settled, cancelled or added: an open Requests page is out of date.</summary>
public sealed record MusicRequestsChangedEvent : IEvent;

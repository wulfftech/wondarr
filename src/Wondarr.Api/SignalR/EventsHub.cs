using Microsoft.AspNetCore.SignalR;
using Wondarr.Api.Authentication;
using Wondarr.Core.Domain;

namespace Wondarr.Api.SignalR;

/// <summary>
/// The events hub the UI connects to at <c>/signalr/events</c>. It has no server-callable methods:
/// everything travels from the server to the clients, so the strongly typed
/// <see cref="IEventsClient"/> is the whole contract.
/// </summary>
public sealed class EventsHub : Hub<IEventsClient>
{
}

/// <summary>
/// Files every connection under its level, so a message goes only to the levels that may read what it holds
/// (ADR-0017). This is known before the client hears that it is connected; joining a group would come after, and
/// what was sent in between would be lost.
/// </summary>
public sealed class AccessLevelIdProvider : IUserIdProvider
{
    /// <summary>The names of <paramref name="lowest"/> and the levels above it.</summary>
    /// <param name="lowest">The lowest level that may read a message.</param>
    public static IReadOnlyList<string> From(AccessLevel lowest) =>
        [.. Enum.GetValues<AccessLevel>().Where(level => level >= lowest).Select(level => level.ToString())];

    /// <inheritdoc />
    public string? GetUserId(HubConnectionContext connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        return connection.User.Access()?.ToString();
    }
}

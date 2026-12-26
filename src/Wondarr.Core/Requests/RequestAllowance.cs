using Wondarr.Core.Domain;
using Wondarr.Core.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Wondarr.Core.Requests;

/// <summary>What a requester may still ask for.</summary>
/// <param name="Limit">Songs in seven days; 0 is no limit.</param>
/// <param name="Used">Songs requested in the last seven days.</param>
public sealed record RequestAllowance(int Limit, int Used)
{
    /// <summary>The window the limit counts over.</summary>
    internal static readonly TimeSpan Window = TimeSpan.FromDays(7);

    /// <summary>How many songs are left, or <see langword="null"/> without a limit.</summary>
    public int? Left => Limit == 0 ? null : Math.Max(0, Limit - Used);

    /// <summary>The requests that count: made inside the window and not declined.</summary>
    internal static IQueryable<MusicRequest> Counted(IQueryable<MusicRequest> requests, TimeProvider time)
    {
        var since = time.GetUtcNow().UtcDateTime - Window;

        return requests.Where(request => request.CreatedAt > since && request.State != MusicRequestState.Declined);
    }

    /// <summary>The songs one requester has used.</summary>
    internal static Task<int> UsedAsync(
        WondarrDbContext database,
        long requesterId,
        TimeProvider time,
        CancellationToken cancellationToken) =>
        Counted(database.MusicRequests, time)
            .Where(request => request.RequesterId == requesterId)
            .SumAsync(request => request.SongCount, cancellationToken);
}

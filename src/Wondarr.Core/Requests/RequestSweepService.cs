using Wondarr.Core.Domain;
using Wondarr.Core.Jobs;
using Wondarr.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Wondarr.Core.Requests;

/// <summary>
/// Queues the add of every request that is approved and not added yet, at start-up and every
/// <see cref="Interval"/>. That is what a restart in the middle of an add leaves, or a crash between approving
/// and queueing. A request whose add is queued or running already is not queued twice: the command queue
/// answers an identical command with the one it has.
/// </summary>
/// <remarks>
/// Registered after the command executor, which orphans the commands the last process left behind before
/// anything here runs.
/// </remarks>
public sealed partial class RequestSweepService : BackgroundService
{
    /// <summary>How often it looks.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<RequestSweepService> _logger;

    /// <summary>Initialises a new instance of the <see cref="RequestSweepService"/> class.</summary>
    /// <param name="scopes">Gives the database and the command queue a scope of their own.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The log sink.</param>
    public RequestSweepService(
        IServiceScopeFactory scopes,
        TimeProvider time,
        ILogger<RequestSweepService> logger)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _scopes = scopes;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, _time);

        try
        {
            do
            {
                await SweepAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    /// <summary>One pass.</summary>
    private async Task SweepAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<WondarrDbContext>();
            var commands = scope.ServiceProvider.GetRequiredService<ICommandQueue>();

            var unfinished = await database.MusicRequests
                .Where(request => request.State == MusicRequestState.Approved && request.AddedAt == null)
                .OrderBy(request => request.Id)
                .Select(request => request.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var id in unfinished)
            {
                await MusicRequestService
                    .EnqueueAddAsync(commands, id, CommandTrigger.Scheduled, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // This must never stop the host; the next pass tries again.
            LogFailed(_logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not queue the approved requests that are not added yet")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}

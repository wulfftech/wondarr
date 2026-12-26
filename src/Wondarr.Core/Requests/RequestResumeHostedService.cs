using Wondarr.Core.Domain;
using Wondarr.Core.Jobs;
using Wondarr.Core.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Wondarr.Core.Requests;

/// <summary>
/// At startup, queues the add of every approved request a restart interrupted. Registered after the command
/// executor, which orphans the commands the last process left behind.
/// </summary>
public sealed partial class RequestResumeHostedService : IHostedService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<RequestResumeHostedService> _logger;

    /// <summary>Initialises a new instance of the <see cref="RequestResumeHostedService"/> class.</summary>
    /// <param name="scopes">Gives the database and the command queue a scope of their own.</param>
    /// <param name="logger">The log sink.</param>
    public RequestResumeHostedService(IServiceScopeFactory scopes, ILogger<RequestResumeHostedService> logger)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(logger);

        _scopes = scopes;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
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
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // This must never stop the host; the next start tries again.
            LogFailed(_logger, exception);
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not queue the approved requests an earlier run left unfinished")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}

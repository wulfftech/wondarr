using Wondarr.Api.Authentication;
using Wondarr.Api.Paging;
using Wondarr.Core.Domain;
using Wondarr.Core.Jobs;
using Wondarr.Core.Requests;
using Microsoft.AspNetCore.Mvc;

namespace Wondarr.Api.Requests;

/// <summary>The owner's side of requests: the queue of requests, the people and the settings.</summary>
[ApiController]
[RequiresAccess(AccessLevel.Manage)]
[Route("api/v1")]
public sealed class MusicRequestController : ControllerBase
{
    private const string SortKey = "createdAt";

    private readonly IMusicRequestService _requests;
    private readonly IRequesterService _requesters;
    private readonly IRequestSettingsService _settings;
    private readonly ICommandQueue _commands;

    /// <summary>Initialises a new instance of the <see cref="MusicRequestController"/> class.</summary>
    /// <param name="requests">The requests.</param>
    /// <param name="requesters">The people.</param>
    /// <param name="settings">The settings.</param>
    /// <param name="commands">Runs the health checks again when the settings change.</param>
    public MusicRequestController(
        IMusicRequestService requests,
        IRequesterService requesters,
        IRequestSettingsService settings,
        ICommandQueue commands)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(requesters);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(commands);

        _requests = requests;
        _requesters = requesters;
        _settings = settings;
        _commands = commands;
    }

    /// <summary>Lists requests, newest first.</summary>
    /// <param name="pending">Whether to list the ones that wait, or the settled ones.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    [HttpGet("request")]
    [Produces("application/json")]
    public async Task<ActionResult<PagingResource<MusicRequestResource>>> GetRequests(
        bool pending = true,
        CancellationToken cancellationToken = default)
    {
        var paging = Request.ToPagingSpec();
        var page = await _requests.GetPageAsync(paging, pending, cancellationToken).ConfigureAwait(false);

        return Ok(page.ToPagingResource(paging, SortKey, MusicRequestResource.From));
    }

    /// <summary>Whether anybody can request, and how many requests wait.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    [HttpGet("request/status")]
    [Produces("application/json")]
    public async Task<ActionResult<MusicRequestStatusResource>> GetRequestStatus(CancellationToken cancellationToken)
    {
        var settings = await _settings.GetAsync(cancellationToken).ConfigureAwait(false);

        return Ok(new MusicRequestStatusResource(
            settings.Enabled || settings.UsersMayRequest,
            await _requests.CountPendingAsync(cancellationToken).ConfigureAwait(false),
            settings.UsersMayRequest));
    }

    /// <summary>Approves a request, and everyone else's waiting request for the same thing.</summary>
    /// <param name="id">The request.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>204; 404 when it does not wait any more.</returns>
    [HttpPost("request/{id:long}/approve")]
    public Task<IActionResult> ApproveRequest(long id, CancellationToken cancellationToken) =>
        SettleAsync(id, approve: true, cancellationToken);

    /// <summary>Declines a request, and everyone else's waiting request for the same thing.</summary>
    /// <param name="id">The request.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>204; 404 when it does not wait any more.</returns>
    [HttpPost("request/{id:long}/decline")]
    public Task<IActionResult> DeclineRequest(long id, CancellationToken cancellationToken) =>
        SettleAsync(id, approve: false, cancellationToken);

    /// <summary>Reads the settings.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    [HttpGet("request/settings")]
    [RequiresAccess(AccessLevel.Admin)]
    [Produces("application/json")]
    public async Task<ActionResult<RequestSettingsResource>> GetRequestSettings(CancellationToken cancellationToken) =>
        Ok(RequestSettingsResource.From(await _settings.GetAsync(cancellationToken).ConfigureAwait(false)));

    /// <summary>Replaces the settings.</summary>
    /// <param name="resource">The new values.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpPut("request/settings")]
    [RequiresAccess(AccessLevel.Admin)]
    [Consumes("application/json")]
    [Produces("application/json")]
    public async Task<ActionResult<RequestSettingsResource>> UpdateRequestSettings(
        [FromBody] RequestSettingsResource resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        try
        {
            var saved = await _settings.UpdateAsync(resource.ToSettings(), cancellationToken).ConfigureAwait(false);

            // The warning about an open main app belongs beside the switch that causes it, not 15 minutes later.
            await _commands
                .EnqueueAsync(CheckHealthCommandHandler.CommandName, null, CommandTrigger.Manual, cancellationToken)
                .ConfigureAwait(false);

            return Ok(RequestSettingsResource.From(saved));
        }
        catch (RequestSettingsException exception)
        {
            return Invalid(exception);
        }
    }

    /// <summary>Lists everyone who has signed in to the request page or used requests in the app.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    [HttpGet("requester")]
    [Produces("application/json")]
    public async Task<ActionResult<IReadOnlyList<RequesterResource>>> GetRequesters(CancellationToken cancellationToken)
    {
        var requesters = await _requesters.ListAsync(cancellationToken).ConfigureAwait(false);

        return Ok(requesters.Select(RequesterResource.From).ToList());
    }

    /// <summary>Changes a requester's approval, limit and access.</summary>
    /// <param name="id">The requester.</param>
    /// <param name="resource">The fields to change; a missing one is left alone.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpPut("requester/{id:long}")]
    [Consumes("application/json")]
    [Produces("application/json")]
    public async Task<ActionResult<RequesterResource>> UpdateRequester(
        long id,
        [FromBody] RequesterInputResource resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        try
        {
            var saved = await _requesters
                .UpdateAsync(id, resource.Approval, resource.WeeklySongLimit, resource.Enabled, cancellationToken)
                .ConfigureAwait(false);

            return saved is null ? NotFound() : Ok(RequesterResource.From(saved));
        }
        catch (RequestSettingsException exception)
        {
            return Invalid(exception);
        }
    }

    private async Task<IActionResult> SettleAsync(long id, bool approve, CancellationToken cancellationToken) =>
        await _requests.SettleAsync(id, approve, cancellationToken).ConfigureAwait(false) ? NoContent() : NotFound();

    private ActionResult Invalid(RequestSettingsException exception)
    {
        ModelState.AddModelError(exception.Field, exception.Message);

        return ValidationProblem(ModelState);
    }
}

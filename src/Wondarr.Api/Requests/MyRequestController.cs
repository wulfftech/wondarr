using Wondarr.Api.Authentication;
using Wondarr.Core.Domain;
using Wondarr.Core.Requests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Wondarr.Api.Requests;

/// <summary>
/// Requests by signed-in users of the app (ADR-0017): the request page's calls, on the app's own session. Each
/// user has a requester row of their own, with the same limits, approval and queue.
/// </summary>
[ApiController]
[RequiresAccess(AccessLevel.Read)]
[MyRequester]
[Route("api/v1/myrequest")]
public sealed class MyRequestController : RequestingController
{
    /// <summary>Initialises a new instance of the <see cref="MyRequestController"/> class.</summary>
    /// <param name="requests">Makes and lists requests.</param>
    /// <param name="limits">How often each of these may be used.</param>
    public MyRequestController(IMusicRequestService requests, RequestPageLimits limits)
        : base(requests, limits)
    {
    }

    /// <inheritdoc />
    protected override long RequesterId => (long)HttpContext.Items[MyRequesterAttribute.ItemKey]!;

    /// <inheritdoc />
    protected override ActionResult AccessOff() => MyRequesterAttribute.Refusal("Requests are off for you");

    /// <summary>The requester's own requests, newest first.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    [HttpGet]
    public Task<ActionResult<IReadOnlyList<OwnRequestResource>>> List(CancellationToken cancellationToken) =>
        ListOwnAsync(cancellationToken);

    /// <summary>Asks for a song, an album or an artist.</summary>
    /// <param name="resource">What to ask for.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>What it reads as now; 409 when it does not fit the week's limit.</returns>
    [HttpPost]
    [Consumes("application/json")]
    public Task<ActionResult<RequestAnswerResource>> Create(
        [FromBody] RequestInputResource resource,
        CancellationToken cancellationToken) =>
        CreateOwnAsync(resource, cancellationToken);

    /// <summary>Takes back a request the owner has not answered.</summary>
    /// <param name="id">The request; somebody else's is not found.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    [HttpDelete("{id:long}")]
    public Task<IActionResult> Cancel(long id, CancellationToken cancellationToken) =>
        CancelOwnAsync(id, cancellationToken);

    /// <summary>
    /// Stands in front of every action: 404 while requests by users are off, 403 for a caller without an account
    /// or whose own requests are off, and otherwise the caller's requester row, made at the first use. It runs
    /// before the input is looked at.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    private sealed class MyRequesterAttribute : Attribute, IAsyncResourceFilter
    {
        public const string ItemKey = "Wondarr.Requests.MyRequester";

        public static ObjectResult Refusal(string title, int status = StatusCodes.Status403Forbidden) =>
            new(new ProblemDetails { Status = status, Title = title }) { StatusCode = status };

        public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
        {
            var http = context.HttpContext;
            var settings = await http.RequestServices
                .GetRequiredService<IRequestSettingsService>()
                .GetAsync(http.RequestAborted)
                .ConfigureAwait(false);

            if (!settings.UsersMayRequest)
            {
                context.Result = Refusal("Not Found", StatusCodes.Status404NotFound);
                return;
            }

            if (http.User.AccountId() is not { } accountId)
            {
                context.Result = Refusal("Sign in as a user to request");
                return;
            }

            var requester = await http.RequestServices
                .GetRequiredService<IRequesterService>()
                .ForAccountAsync(accountId, http.User.Identity?.Name ?? string.Empty, http.RequestAborted)
                .ConfigureAwait(false);

            if (!requester.Enabled)
            {
                context.Result = Refusal("Requests are off for you");
                return;
            }

            http.Items[ItemKey] = requester.Id;
            http.Response.Headers.CacheControl = "no-store";

            await next().ConfigureAwait(false);
        }
    }
}

using System.Globalization;
using System.Threading.RateLimiting;
using Wondarr.Api.Extensions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Wondarr.Api.Requests;

/// <summary>
/// How often requests may be used, on the request page and in the app. A sign-in is counted per address,
/// everything else per requester.
/// Searches and requests reach MusicBrainz and Deezer through the same gates as the app's own work, so one
/// person must not fill them.
/// </summary>
public sealed class RequestPageLimits : IDisposable
{
    /// <summary>Sign-ins one address may start in a minute.</summary>
    public const int SignInStartsPerMinute = 10;

    /// <summary>Sign-in checks one address may make in a minute; the page makes one every two seconds.</summary>
    public const int SignInChecksPerMinute = 60;

    /// <summary>Searches one requester may make in a minute.</summary>
    public const int SearchesPerMinute = 10;

    /// <summary>New requests one requester may make in a minute.</summary>
    public const int RequestsPerMinute = 10;

    /// <summary>Previews one requester may play in a minute.</summary>
    public const int PreviewsPerMinute = 30;

    private readonly PartitionedRateLimiter<string> _signInStarts = PerMinute(SignInStartsPerMinute);
    private readonly PartitionedRateLimiter<string> _signInChecks = PerMinute(SignInChecksPerMinute);
    private readonly PartitionedRateLimiter<string> _searches = PerMinute(SearchesPerMinute);
    private readonly PartitionedRateLimiter<string> _requests = PerMinute(RequestsPerMinute);
    private readonly PartitionedRateLimiter<string> _previews = PerMinute(PreviewsPerMinute);

    private readonly PartitionedRateLimiter<string> _searching = PartitionedRateLimiter.Create<string, string>(key =>
        RateLimitPartition.GetConcurrencyLimiter(
            key,
            _ => new ConcurrencyLimiterOptions { PermitLimit = 1, QueueLimit = 0 }));

    /// <summary>Counts a sign-in start; <see langword="null"/> when it may go on, else the 429.</summary>
    internal ObjectResult? SignInStart(HttpContext context) => Take(_signInStarts, AddressOf(context), context);

    /// <summary>Counts a sign-in check.</summary>
    internal ObjectResult? SignInCheck(HttpContext context) => Take(_signInChecks, AddressOf(context), context);

    /// <summary>Counts a new request.</summary>
    internal ObjectResult? Request(HttpContext context, long requesterId) => Take(_requests, Key(requesterId), context);

    /// <summary>Counts a preview.</summary>
    internal ObjectResult? Preview(HttpContext context, long requesterId) => Take(_previews, Key(requesterId), context);

    /// <summary>Counts a search and takes the requester's only search place; dispose the lease when it is done.</summary>
    internal ObjectResult? Search(HttpContext context, long requesterId, out RateLimitLease? lease)
    {
        lease = null;

        if (Take(_searches, Key(requesterId), context) is { } refused)
        {
            return refused;
        }

        var place = _searching.AttemptAcquire(Key(requesterId));

        if (!place.IsAcquired)
        {
            place.Dispose();

            return TooMany(context, TimeSpan.FromSeconds(2));
        }

        lease = place;

        return null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _signInStarts.Dispose();
        _signInChecks.Dispose();
        _searches.Dispose();
        _requests.Dispose();
        _previews.Dispose();
        _searching.Dispose();
    }

    private static PartitionedRateLimiter<string> PerMinute(int permits) =>
        PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetFixedWindowLimiter(
            key,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

    private static ObjectResult? Take(PartitionedRateLimiter<string> limiter, string key, HttpContext context)
    {
        using var lease = limiter.AttemptAcquire(key);

        return lease.IsAcquired
            ? null
            : TooMany(
                context,
                lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : TimeSpan.FromMinutes(1));
    }

    private static ObjectResult TooMany(HttpContext context, TimeSpan wait)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
        context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);

        return new ObjectResult(new ProblemDetails
        {
            Status = StatusCodes.Status429TooManyRequests,
            Title = "Too many requests",
            Detail = $"Try again in {seconds} s",
        })
        {
            StatusCode = StatusCodes.Status429TooManyRequests,
        };
    }

    private static string AddressOf(HttpContext context) => LoginRateLimiting.PartitionKey(context.GetRemoteIp());

    private static string Key(long requesterId) => requesterId.ToString(CultureInfo.InvariantCulture);
}

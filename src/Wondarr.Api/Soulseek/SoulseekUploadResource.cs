using Wondarr.Sources.Slskd;

namespace Wondarr.Api.Soulseek;

/// <summary>One file a peer is taking, or took, from the Soulseek share.</summary>
/// <param name="Id">slskd's id for the transfer.</param>
/// <param name="Username">The peer.</param>
/// <param name="File">The file's name: the last segment of its path.</param>
/// <param name="Folder">The folder holding it: the last segment of its parent path.</param>
/// <param name="Size">The file's size in bytes.</param>
/// <param name="State"><c>queued</c>, <c>inProgress</c>, <c>succeeded</c>, <c>cancelled</c> or <c>failed</c>.</param>
/// <param name="PercentComplete">How complete the upload is, as a percentage.</param>
/// <param name="AverageSpeed">The average speed so far, in bytes per second.</param>
/// <param name="BytesTransferred">How many bytes have been sent.</param>
/// <param name="RequestedAt">When the peer asked for the file.</param>
/// <param name="StartedAt">When the bytes started moving.</param>
/// <param name="EndedAt">When the upload stopped, for whatever reason.</param>
/// <param name="Error">Why the upload failed, when it did.</param>
public sealed record SoulseekUploadResource(
    Guid Id,
    string Username,
    string File,
    string Folder,
    long Size,
    string State,
    double PercentComplete,
    double AverageSpeed,
    long BytesTransferred,
    DateTimeOffset RequestedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    string? Error);

/// <summary>The uploads on the Activity page: what is going out now or waiting, and what finished.</summary>
/// <param name="Active">Uploads that have not finished, in progress first, then by request time.</param>
/// <param name="Finished">Finished uploads, newest first, at most <see cref="SoulseekUploadMapper.MaxFinished"/>.</param>
public sealed record SoulseekUploadsResource(
    IReadOnlyList<SoulseekUploadResource> Active,
    IReadOnlyList<SoulseekUploadResource> Finished);

/// <summary>Turns slskd's upload list into the resource the Activity page reads.</summary>
public static class SoulseekUploadMapper
{
    /// <summary>The most finished uploads returned.</summary>
    public const int MaxFinished = 200;

    /// <summary>The Wondarr state string for one of slskd's state strings.</summary>
    public static string MapState(string? slskdState)
    {
        var state = SlskdTransferStates.Parse(slskdState);

        if (state.HasFlag(SlskdTransferState.Completed))
        {
            if (state.HasFlag(SlskdTransferState.Succeeded))
            {
                return "succeeded";
            }

            // Errored, Rejected, TimedOut, Aborted and anything unrecognised are all a failure.
            return state.HasFlag(SlskdTransferState.Cancelled) ? "cancelled" : "failed";
        }

        return state.HasFlag(SlskdTransferState.InProgress) || state.HasFlag(SlskdTransferState.Initializing)
            ? "inProgress"
            : "queued";
    }

    /// <summary>Flattens, splits and orders slskd's per-peer groups.</summary>
    public static SoulseekUploadsResource Map(IEnumerable<SlskdUserTransfers> groups)
    {
        ArgumentNullException.ThrowIfNull(groups);

        var all = groups
            .SelectMany(group => group.Directories.SelectMany(directory => directory.Files.Select(file => (group, file))))
            .Where(entry => !entry.file.Removed)
            .Select(entry => ToResource(entry.group.Username, entry.file))
            .ToList();

        var active = all
            .Where(upload => upload.State is "queued" or "inProgress")
            .OrderBy(upload => upload.State == "inProgress" ? 0 : 1)
            .ThenBy(upload => upload.RequestedAt)
            .ToList();

        var finished = all
            .Where(upload => upload.State is not ("queued" or "inProgress"))
            .OrderByDescending(upload => upload.EndedAt ?? upload.RequestedAt)
            .Take(MaxFinished)
            .ToList();

        return new SoulseekUploadsResource(active, finished);
    }

    /// <summary>The last segment of a remote path; remote paths use backslashes.</summary>
    public static string LastSegment(string path)
    {
        var segments = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);

        return segments.Length == 0 ? string.Empty : segments[^1];
    }

    /// <summary>The last segment of a remote path's parent; empty when the path has no parent.</summary>
    public static string ParentSegment(string path)
    {
        var segments = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);

        return segments.Length < 2 ? string.Empty : segments[^2];
    }

    private static SoulseekUploadResource ToResource(string username, SlskdTransfer transfer) => new(
        transfer.Id,
        string.IsNullOrEmpty(transfer.Username) ? username : transfer.Username,
        LastSegment(transfer.Filename),
        ParentSegment(transfer.Filename),
        transfer.Size,
        MapState(transfer.State),
        transfer.PercentComplete,
        transfer.AverageSpeed,
        transfer.BytesTransferred,
        Utc(transfer.RequestedAt),
        transfer.StartedAt is { } started ? Utc(started) : null,
        transfer.EndedAt is { } ended ? Utc(ended) : null,
        string.IsNullOrWhiteSpace(transfer.Exception) ? null : transfer.Exception);

    private static DateTimeOffset Utc(DateTime value) =>
        new(value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime());
}

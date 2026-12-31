using Wondarr.Core.Domain;
using Wondarr.Core.Requests;

namespace Wondarr.Api.Requests;

/// <summary>A request as the owner sees it.</summary>
/// <param name="Id">The request.</param>
/// <param name="Kind">What was asked for.</param>
/// <param name="Title">The title, or the artist's name.</param>
/// <param name="Artist">The credit; <see langword="null"/> for an artist.</param>
/// <param name="CoverUrl">The cover or picture at the provider.</param>
/// <param name="SongCount">How many songs it adds.</param>
/// <param name="RequesterName">Who asked.</param>
/// <param name="Status">What it reads as.</param>
/// <param name="Have">Songs with a file.</param>
/// <param name="Total">Songs asked for, those that could not be added included.</param>
/// <param name="Message">What went wrong with the add, or <see langword="null"/>.</param>
/// <param name="CreatedAt">When it was made.</param>
public sealed record MusicRequestResource(
    long Id,
    MusicRequestKind Kind,
    string Title,
    string? Artist,
    string? CoverUrl,
    int SongCount,
    string RequesterName,
    RequestStatus Status,
    int Have,
    int Total,
    string? Message,
    DateTime CreatedAt)
{
    internal static MusicRequestResource From(RequestView view) => new(
        view.Request.Id,
        view.Request.Kind,
        view.Request.Title,
        view.Request.ArtistCredit,
        view.Request.CoverUrl,
        view.Request.SongCount,
        view.RequesterName,
        view.Status,
        view.Have,
        view.Total,
        view.Request.Message,
        view.Request.CreatedAt);
}

/// <summary>What the navigation needs to know.</summary>
/// <param name="Enabled">Whether anybody can request: the request page or requests by users are on.</param>
/// <param name="Pending">How many requests wait.</param>
/// <param name="UsersMayRequest">Whether signed-in users may request.</param>
public sealed record MusicRequestStatusResource(bool Enabled, int Pending, bool UsersMayRequest);

/// <summary>A person who may request.</summary>
/// <param name="Id">The requester.</param>
/// <param name="Name">Their Plex name, or their name in the app.</param>
/// <param name="Approval">Whether their requests wait for the owner.</param>
/// <param name="WeeklySongLimit">Songs in seven days; 0 is no limit.</param>
/// <param name="SongsThisWeek">Songs requested in the last seven days.</param>
/// <param name="Enabled">Whether they may request.</param>
/// <param name="LastSeenAt">When they last used it.</param>
/// <param name="Provider">Where they come from: <c>plex</c> (the request page) or <c>account</c> (a user of the app).</param>
public sealed record RequesterResource(
    long Id,
    string Name,
    RequestApproval Approval,
    int WeeklySongLimit,
    int SongsThisWeek,
    bool Enabled,
    DateTime? LastSeenAt,
    string Provider)
{
    internal static RequesterResource From(RequesterView view) => new(
        view.Requester.Id,
        view.Requester.Name,
        view.Requester.Approval,
        view.Requester.WeeklySongLimit,
        view.SongsThisWeek,
        view.Requester.Enabled,
        view.Requester.LastSeenAt,
        view.Requester.Provider);
}

/// <summary>A change to one requester; a missing field is left alone.</summary>
/// <param name="Approval">Whether their requests wait for the owner.</param>
/// <param name="WeeklySongLimit">Songs in seven days, 0 to 500; 0 is no limit.</param>
/// <param name="Enabled">Whether they may request.</param>
public sealed record RequesterInputResource(
    RequestApproval? Approval = null,
    int? WeeklySongLimit = null,
    bool? Enabled = null);

/// <summary>The settings of requests.</summary>
/// <param name="Enabled">Whether the request page is on.</param>
/// <param name="QualityProfileId">The profile requested songs get, or <see langword="null"/> for the standard one.</param>
/// <param name="LibraryId">The library requested songs are filed in, or <see langword="null"/> for the default one.</param>
/// <param name="NewRequesterApproval">The approval a new requester starts with.</param>
/// <param name="NewRequesterWeeklySongLimit">The weekly limit a new requester starts with, 0 to 500; 0 is no limit.</param>
/// <param name="UsersMayRequest">Whether signed-in users of the app may request; left out, it is on.</param>
public sealed record RequestSettingsResource(
    bool Enabled,
    long? QualityProfileId,
    long? LibraryId,
    RequestApproval NewRequesterApproval,
    int NewRequesterWeeklySongLimit,
    bool UsersMayRequest = true)
{
    internal static RequestSettingsResource From(RequestSettings settings) => new(
        settings.Enabled,
        settings.QualityProfileId,
        settings.LibraryId,
        settings.NewRequesterApproval,
        settings.NewRequesterWeeklySongLimit,
        settings.UsersMayRequest);

    internal RequestSettings ToSettings() => new()
    {
        Enabled = Enabled,
        QualityProfileId = QualityProfileId,
        LibraryId = LibraryId,
        NewRequesterApproval = NewRequesterApproval,
        NewRequesterWeeklySongLimit = NewRequesterWeeklySongLimit,
        UsersMayRequest = UsersMayRequest,
    };
}

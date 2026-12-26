# ADR-0015: Request page: Plex sign-in, songs and albums, an owner queue, everything under /request

**Status:** Proposed · **Date:** 2026-12-26 · **Deciders:** owner

Mockup: `docs/mockups/request-page/index.html`.

## Context
Household members should be able to ask for music without using the app. What the code offers today:

- **One user.** The app has a single stored login and no roles. `auth: external` and `auth: none` both authenticate everyone as `Anonymous`; no header from a proxy is read, so the app never knows who is asking.
- **The web UI holds the API key.** `GET /initialize.json` hands it to whoever passes the UI policy, and the key opens all of `/api/v1`. A requester must never pass that policy.
- **The local network is let in by default.** `auth_required: disabledForLocalAddresses` skips the login for a LAN caller. A separate page does not close that door.
- **Plex sign-in exists.** `IPlexTvClient` creates a PIN, polls it and lists the servers a token can reach. It serves the owner's connection only.
- **Adds exist for songs and albums.** `ISongService.AddAsync` adds one song; the `AddAlbum` command adds an album's missing tracks. There is no artist add, because the unit is a recording (ADR-0001).

## Decision

**Off by default.** `requests.enabled`, on Settings → Requests. While it is off, every `/request` route answers 404 and the Requests navigation item is hidden.

**Who.** A requester signs in with Plex. The PIN flow runs with the requester's own account. They are let in when plex.tv lists the selected Plex server for that account. The numeric Plex account id identifies them; the Plex username is the display name. The token is used for those two reads and then dropped, never stored or logged. The PIN id is bound to the browser that started it by a short-lived protected cookie, so another caller cannot finish the sign-in. A first sign-in creates the requester with the defaults for new requesters.

**What.** A song or a whole album. Search uses what Add songs uses: `IIdentityResolver.SearchPartialAsync` and `IAlbumService.SearchPartialAsync` (MusicBrainz, with Deezer). An album request takes the default release and every track the library does not hold. There is no artist request in the first version; an artist is found through their songs and albums. A 30 s preview is available, so a requester can tell versions apart.

**What the requester sees.** Search, and My requests with a status. Only three states are stored. The rest are derived, so they cannot drift from the library.

| Status | Meaning | Source |
|---|---|---|
| Requested | Waiting for the owner | stored |
| Approved | Accepted, the song is not in Wondarr yet | stored |
| Searching | The song exists and has no file; an album shows `3 / 5` | derived |
| Available | The song, or every song of the album, has a file | derived |
| Declined | The owner said no | stored |

A requester can cancel a request while it is Requested. A song that already has a file shows Available in the results and cannot be requested. One that is already wanted shows Searching.

**What the owner sees.** A Requests page with a count in the navigation:
- **Pending:** Approve and Decline per request. Requests for the same recording or album are settled together.
- **History:** settled requests with their status.
- **Requesters:** per person, Approval (Ask or Auto), Songs per week, Access.

**Limit.** Songs requested in the last seven days, default 20, 0 for no limit. An album counts every song it would add. Cancelled and declined requests do not count. A request that does not fit has a disabled button, and the server refuses it.

**How a request becomes an add.** Approval, by the owner or automatic, goes through one `RequestService`:
- **Song:** `ISongService.AddAsync` with `AddedBy = "request:{id}"`, `Monitored = true`, and `requests.quality_profile_id` and `requests.library_id`. Unset means the Standard profile and the default library. The library decides the root folder and layout. `search.search_on_add` applies as for any add.
- **Album:** the `AddAlbum` command, with the track keys saved when the request was made. The command body and `AlbumAddRequest` gain an `AddedBy`; today it is always `"album"`.
- **The song already exists:** it is linked, and set to monitored when it was not.
- **The add fails:** the request goes back to Requested with the message on the owner's row. The requester sees no error detail.

From there the song is an ordinary wanted song: same sources, verification and upgrades. Deleting it takes the request off the requester's list and keeps it in History.

**Stored.** Three tables, one migration:

| Table | Key columns |
|---|---|
| `requester` | `provider` (plex), `external_id` (unique with provider), `name`, `approval` (ask/auto), `weekly_song_limit`, `enabled`, `session_stamp`, `last_seen_at` |
| `request` | `requester_id`, `kind` (song/album), `source`, `source_id`, `title`, `artist_credit`, `cover_url?`, `song_count`, `state` (requested/approved/declined), `decided_at?`, `command_id?`, `message?` |
| `request_item` | `request_id`, `mb_recording_id?`, `deezer_id?`, `song_id?` (null when the song is deleted) |

A requester has at most one open request per `kind`, `source` and `source_id`. The names and account ids are personal data: they stay in the database and its backups and are left out of logs.

**Notifications.** One new event, `request`, sent when a request needs the owner. No existing notification subscribes to it, so nothing is sent until the owner ticks it. The current providers carry it; ntfy goes through Apprise. Automatic approvals send nothing. Requesters get no notifications in the first version.

**Security.**
- **One prefix.** The page, its assets and its API all live under `/request`. A proxy that publishes the feature forwards that prefix and nothing else.
- **Its own bundle.** A second Vite entry point with no main-app routes, no `initialize.json`, no API key and no SignalR.
- **Its own scheme.** A `Requester` cookie scheme and policy, cookie path `/request`, `HttpOnly`, `SameSite=Lax`, `Secure` over HTTPS. The `UI`, `API` and `SignalR` policies never accept it. The requester API accepts neither the API key nor the local-address bypass.
- **A small API.** `/request/api`: sign-in, me, search, preview, my requests, create, cancel. It never returns a song id, path, quality, library name or another person's request. Library contents show only as the status of a search result.
- **Server-side checks.** Create looks the id up again and works out title and song count itself. Every read and cancel is filtered by the signed-in requester. Writes need a JSON body and a same-origin `Origin`.
- **Rate limits.** Per requester: 10 searches a minute, one at a time, and 30 previews a minute. Per address: 10 sign-in starts a minute. All answer 429 with `Retry-After`. Searches share the app's MusicBrainz and Deezer gates.
- **Access off is immediate.** Each request checks the `requester` row and its stamp. A session lasts 30 days at most, then the Plex server check runs again.
- **The main app.** With the page on, a health check warns when the main app opens without a login: `auth: none`, or `disabledForLocalAddresses`. With `auth: external`, the proxy must keep its own sign-in on every path except `/request`; the deployment guide says so.

## Consequences
- The app gets its first notion of a person other than the owner. Requesters are not app users and hold no role in the main app.
- Requesters need their own Plex account with access to the server. Managed Plex Home profiles without a login of their own cannot sign in.
- plex.tv has to be reachable for a sign-in, not for an existing session.
- Tests must prove the separation: every main-app route refuses a requester cookie, and `/request` never returns the API key.
- A search by a requester waits at the same MusicBrainz gate as the app's own work.

## Open decisions

| # | Question | Options | Recommended |
|---|---|---|---|
| 1 | How do requesters sign in? | A: Plex. B: the proxy's signed-in user header, accepted only with a secret the proxy adds. C: both | A |
| 2 | What happens on a first sign-in? | A: access on, approval Ask. B: access off until the owner turns it on | A |
| 3 | What can be requested? | A: songs and albums. B: also an artist, meaning their ten most played songs | A |
| 4 | What is the default limit? | A: 20 songs a week, albums count per song. B: 5 requests a week, an album counts as one. C: none | A |
| 5 | Where can the page be opened? | A: the home network. B: also the internet, with the proxy forwarding `/request` only | A |
| 6 | Must the main app ask for a login on the home network once the page is on? | A: warn in health checks. B: refuse to turn the page on without it. C: neither | A |

## References
`docs/adr/0001-unit-of-work-is-a-recording.md` · `docs/adr/0010-arr-conventions-and-port.md` · `docs/architecture/ARCHITECTURE.md` §5.4, §5.6, §5.7 · `src/Wondarr.Api/Authentication/` · `src/Wondarr.Core/Plex/PlexTvClient.cs` · `src/Wondarr.Core/Albums/AlbumService.cs`

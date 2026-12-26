# ADR-0015: Request page: Plex sign-in, songs, albums and artists, an owner queue, everything under /request

**Status:** Accepted · **Date:** 2026-12-26 · **Deciders:** owner

Mockup: `docs/mockups/request-page/index.html`.

## Context
Household members should be able to ask for music without using the app. What the code offers today:

- **One user.** The app has a single stored login and no roles. `auth: external` and `auth: none` both authenticate everyone as `Anonymous`; no header from a proxy is read, so the app never knows who is asking.
- **The web UI holds the API key.** `GET /initialize.json` hands it to whoever passes the UI policy, and the key opens all of `/api/v1`. A requester must never pass that policy.
- **The local network is let in by default.** `auth_required: disabledForLocalAddresses` skips the login for a LAN caller. A separate page does not close that door.
- **Plex sign-in exists.** `IPlexTvClient` creates a PIN, polls it and lists the servers a token can reach. It serves the owner's connection only.
- **Adds exist for songs and albums.** `ISongService.AddAsync` adds one song; the `AddAlbum` command adds an album's missing tracks. There is no artist add, because the unit is a recording (ADR-0001).

## Decision

**Off by default.** A switch on Settings → Requests, kept in the `setting` table with the other request settings. It needs a selected Plex server. While it is off, the page and its API answer 404 and the Requests navigation item is hidden.

**Who.** A requester signs in with Plex. The PIN flow runs with the requester's own account. They are let in when plex.tv lists the selected Plex server for that account and that server, at the address the owner chose, accepts the access token plex.tv gave the account for it. The numeric Plex account id identifies them; the Plex username is the display name (`GET /api/v2/user`). The tokens are used for those reads and then dropped, never stored or logged. The PIN id is bound to the browser that started it by a short-lived protected cookie, so another caller cannot finish the sign-in. A first sign-in creates the requester with access on and the defaults for new requesters, so each request needs approval until the owner sets them to Auto.

**What.** A song, a whole album, or an artist.
- **Song and album** search use what Add songs uses: `IIdentityResolver.SearchPartialAsync` and `IAlbumService.SearchPartialAsync` (MusicBrainz, with Deezer). An album request takes the default release and every track the library does not hold.
- **Artist** means their ten most played songs. Artists come from Deezer's artist search, the songs from Deezer's top tracks for that artist (`IDeezerClient.GetArtistTopAsync`), which Deezer orders by plays on Deezer. Repeats of one title count once, so the ten are ten different songs. An artist with fewer gets what there is; one with none cannot be requested. The list is fixed when the request is made: it does not follow later changes, and it is not a subscription.
- A 30 s preview is available for songs, so a requester can tell versions apart.

**What the requester sees.** Search, and My requests with a status. Only three states are stored. The rest are derived, so they cannot drift from the library.

| Status | Meaning | Source |
|---|---|---|
| Requested | Waiting for the owner | stored |
| Approved | Accepted, the song is not in Wondarr yet | stored |
| Searching | The song exists and has no file; an album or artist shows `3 / 5` | derived |
| Available | Every song of the request has a file | derived |
| Partial | Every song that could be added has a file, and at least one is missing; shows `7 / 10` | derived |
| Declined | The owner said no | stored |

A requester can cancel a request while it is Requested. A song that already has a file shows Available in the results and cannot be requested. One that is already wanted shows Searching. For an album or an artist this is worked out when it is requested, because it needs the track list.

**What the owner sees.** A Requests page with a count in the navigation:
- **Pending:** Approve and Decline per request. Requests for the same song, album or artist are settled together. An album or artist shows its number of songs.
- **History:** settled requests with their status.
- **Requesters:** per person, Approval (Ask or Auto), Songs per week, Access.

**Limit.** Songs requested in the last seven days, default 20, 0 for no limit. An album or artist counts the songs it would add, not the ones the library holds. Cancelled and declined requests do not count. The server refuses a request that does not fit and says how many songs it is and how many are left. The owner can change the limit per person.

**How a request becomes an add.** Approval, by the owner or automatic, queues one `AddRequest` command per request. It uses the quality profile and library from Settings → Requests; unset means the Standard profile and the default library. The library decides the root folder and layout. Every song is added with `AddedBy = "request:{id}"` and wanted, and `search.search_on_add` applies as for any add.
- **Song and artist:** `IIdentityResolver.GetIdentityAsync` and `ISongService.AddIdentitiesAsync`, one batch.
- **Album:** `IAlbumService.AddAsync` with the track keys saved when the request was made. `AlbumAddRequest` gains `AddedBy`; until now it was always `"album"`.
- **A song that already exists** is linked, and set to wanted when it was not.
- **Some songs fail:** the rest are added, the owner's row says how many failed, and the request counts only what was added. It never reads Available, and the search offers it again so the requester can ask for the rest; the newer request takes its place on their list. **Nothing could be added:** the request goes back to Requested with the message on the owner's row. The requester sees no error detail.
- **A provider that times out** is a failure like any other. **A restart**, or a crash between approving and queueing, leaves an approved request with no add; one is queued again at start-up and every five minutes.

From there the songs are ordinary wanted songs: same sources, verification and upgrades. Deleting them all takes the request off the requester's list and shows it as Removed in History.

**Stored.** Three tables, one migration:

| Table | Key columns |
|---|---|
| `requester` | `provider` (plex), `external_id` (unique with provider), `name`, `approval` (ask/auto), `weekly_song_limit`, `enabled`, `session_stamp`, `last_seen_at?` |
| `music_request` | `requester_id`, `kind` (song/album/artist), `source`, `source_id`, `release_id?`, `title`, `artist_credit?`, `cover_url?`, `song_count`, `state` (requested/approved/declined), `decided_at?`, `added_at?`, `message?` |
| `music_request_item` | `request_id`, `position`, `title`, `mb_recording_id?`, `deezer_id?`, `song_id?` (null when the song is deleted) |

A requester has at most one request per `kind`, `source` and `source_id` that is not declined. The names and account ids are personal data: they stay in the database and its backups and are left out of logs.

**Notifications.** One new event, `request`, sent when a request needs the owner. No existing notification subscribes to it, so nothing is sent until the owner ticks it. The current providers carry it; ntfy goes through Apprise. Automatic approvals send nothing. One requester causes at most five notifications an hour, because cancelling a request gives its songs back and the weekly limit would not stop a loop; every request still counts in the navigation. Requesters get no notifications in the first version.

**Security.**
- **One prefix.** The page, its assets and its API all live under `/request`. A proxy that publishes the feature forwards that prefix and nothing else.
- **Its own bundle.** A second Vite build with no main-app routes, no `initialize.json`, no API key and no SignalR.
- **Its own scheme.** A `Requester` cookie scheme and policy, cookie path `/request`, `HttpOnly`, `SameSite=Lax`, `Secure` over HTTPS. The `UI`, `API` and `SignalR` policies never accept it. The requester API accepts neither the API key nor the local-address bypass.
- **A small API.** `/request/api`: sign-in, sign-out, me, search, preview, my requests, create, cancel. It never returns a song id, path, quality, library name or another person's request. Library contents show only as the status of a search result.
- **Server-side checks.** Create looks the id up again and works out title and song count itself. Every read and cancel is filtered by the signed-in requester. Writes must come from the page's own origin.
- **Rate limits.** Per requester: 10 searches a minute, one at a time; 10 new requests a minute; 30 previews a minute. Per address: 10 sign-in starts and 60 sign-in checks a minute. All answer 429 with `Retry-After`. Searches share the app's MusicBrainz and Deezer gates.
- **Access off is immediate.** Each request checks the `requester` row and its stamp, and a new request checks it again after its lookup. A session lasts 30 days at most, then the Plex server check runs again.
- **Home network only.** The page is not meant to be published to the internet. **The main app** still opens without a login for home network callers by default, and a separate page does not change that. With the page on, a health check warns when the main app opens without a login: `auth: none`, or `disabledForLocalAddresses`. With `auth: external`, the proxy must keep its own sign-in on every path except `/request`.

## Consequences
- The app gets its first notion of a person other than the owner. Requesters are not app users and hold no role in the main app.
- Requesters need their own Plex account with access to the server. Managed Plex Home profiles without a login of their own cannot sign in.
- plex.tv has to be reachable for a sign-in, not for an existing session.
- Tests must prove the separation: every main-app route refuses a requester cookie, and `/request` never returns the API key.
- A search by a requester waits at the same MusicBrainz gate as the app's own work.

## Risks accepted
- **The PIN flow binds the browser, not the person who approves.** Somebody can start a sign-in and talk another person into approving it, and is then signed in as them. That is how Plex's PIN flow works. It gives that person's requests, limit and Auto setting, not their token or the main app.
- **Signing out clears that browser's cookie only.** A copied cookie works until its 30 days end. Turning Access off ends all of a person's sessions.
- **Sign-in limits are per socket address.** Headers cannot change it, but behind a proxy everyone shares one window, so one person can keep the others from signing in.
- **The Plex server's own answer is only as strict as its settings.** Plex documents the `accessToken` from `/api/v2/resources` as the one to use with that server, so a server under a copied machine identifier gives a token this one refuses. A Plex server that lets networks in without authentication accepts any token from Wondarr's address, and then the identifier on plex.tv's list is the only check. Whether plex.tv lets a second account register an identifier that is in use is not documented.
- **With `auth: external` the health check reads OK** whatever can reach the port directly; the guide says to close it.

## Owner's decisions (2026-12-26)

| Question | Decision |
|---|---|
| How do requesters sign in? | Plex sign-in. A first sign-in gets a person in; each request needs approval until they are set to Auto |
| What can be requested? | Songs, albums, and artists (their ten most played songs) |
| Default limit for a new requester | 20 songs a week; an album or artist counts as the songs it adds; 0 is no limit; editable per person |
| Where can the page be opened? | The home network only, with a health warning while the main app has no login for home network callers |

## References
`docs/adr/0001-unit-of-work-is-a-recording.md` · `docs/adr/0010-arr-conventions-and-port.md` · `docs/architecture/ARCHITECTURE.md` §5.4, §5.6, §5.7 · `src/Wondarr.Api/Authentication/` · `src/Wondarr.Core/Plex/PlexTvClient.cs` · `src/Wondarr.Core/Albums/AlbumService.cs` · https://forums.plex.tv/t/authenticating-with-plex/609370 · https://developer.plex.tv/pms/

# Changelog

All notable changes are recorded here (Keep a Changelog format; Semantic Versioning once released).

## [Unreleased]

## [0.1.30] — 2027-01-01

Everyone can have their own sign-in and access level, and people can sign in with a Windows or Samba domain account, or through Authelia and similar proxies. Update by pulling `:0.1` (or `:0.1.30`), from `ghcr.io/wulfftech/wondarr` or `docker.io/wulfftech/wondarr`.

**Upgrading from 0.1.29:** two database migrations, applied at start. Your login becomes the first Admin and keeps its password. Browsers that were signed in have to sign in once more; the API key stays the same. Going back to 0.1.29 needs the backup Wondarr makes just before it upgrades (`wondarr_pre-0.1.29_…` under **System → Backup**), because the login has moved.

### Added

- **Users with three levels.** Read browses the library and requests music, Manage also adds and edits songs, and Admin does everything. Add people under **Settings → Users**, or give domain groups and users a level. More than one user needs the login required everywhere. See [Users and access](https://wulfftech.github.io/wondarr/guides/users/).
- **Domain sign-in.** People can sign in with their Windows or Samba domain account, and on a domain PC without typing. Off by default: under **Settings → General**, connect with the login of a domain admin or of an account that can manage computer accounts, then choose the groups and users that may come in. Needs https. See [Sign in with a domain account](https://wulfftech.github.io/wondarr/guides/domain-sign-in/).
- **Proxy sign-in.** Authelia, Authentik or another sign-in proxy can sign people in, so nobody signs in twice. Off by default: under **Settings → General**, copy a key into the proxy and list who may come in. See [Sign in through a proxy](https://wulfftech.github.io/wondarr/guides/proxy-sign-in/).
- **Requests by signed-in users.** They can ask for music inside Wondarr, without Plex, with the same limits and approval as the request page. On by default; a switch under **Settings → Requests** turns it off.

### Changed

- The menu ends with Settings and System, and Updates, Tasks, Backup and Logs are under System. The logo is beside the name.
- The web UI works on your login session and no longer sends the API key. Other tools use the key as before.
- Updated ws, js-yaml and minimatch to versions with security fixes.

### Fixed

- A file you pick in interactive search is kept even when its fingerprint names another recording. History marks it for review, and the song's page does not show it as verified. A file that does not play is still refused, and the usual checks still apply to anything Wondarr picks by itself.
- A download is no longer refused as a different recording when MusicBrainz has no length for the recording its fingerprint matched. The title and artist must match, and the file must be as long as the song you added. A file refused for this before stays blocklisted until you remove its entries under **Activity → Blocklist**.
- A Soulseek file named after the song plus a "from" credit, such as "Mangal Rang (From Ramayana)", is tried when the length matches, even if its folders name the composer and not the singer. The fingerprint check still decides.

## [0.1.29] — 2026-12-30

An option to take the best quality first, and songs filed under the soundtrack they first came out on. Update by pulling `:0.1` (or `:0.1.29`), from `ghcr.io/wulfftech/wondarr` or `docker.io/wulfftech/wondarr`.

**Upgrading from 0.1.28:** nothing to do; there is no database migration.

### Added

- **Best quality first.** A switch under **Settings → Indexers** (`search.best_quality_first`), off by default. On, an automatic search asks the next source until a file meets the profile's cutoff, and the better quality is taken before the higher score. A file that may be another version of the song comes last.

### Changed

- Updated TanStack Query, React Router, Lucide, MailKit and other packages.

### Fixed

- A song that first came out on a soundtrack ("Purple Rain", "A Hard Day's Night", "The Bodyguard") can be filed under that album. MusicBrainz marks such an album as a soundtrack, and Wondarr then never used it: the song went to its single or the artist's "Singles", even when you added the album or picked it under **Change album**. A soundtrack made of older songs is still not used on its own. Songs already filed stay where they are until you run **Compact**. If you picked a soundtrack before this version, pick it again: that song was pinned to "Singles".
- **Remove finished torrents** also removes a given-up torrent when Wondarr had imported from the same torrent before, removed it and added it again. The old import made it stay in qBittorrent for as long as it was in the queue history.

## [0.1.28] — 2026-12-28

Two settings for people who use torrents, and a manual search that shows every source. Update by pulling `:0.1` (or `:0.1.28`), from `ghcr.io/wulfftech/wondarr` or `docker.io/wulfftech/wondarr`.

**Upgrading from 0.1.27:** one small database migration, applied at start.

### Added

- **Remove finished torrents.** Wondarr can delete a torrent it added, and its data, once qBittorrent has stopped it at its seeding goal or its download was given up. Off by default: turn it on under **Settings → Download clients** (`import.remove_finished_torrents`). See [qBittorrent](https://wulfftech.github.io/wondarr/sources/qbittorrent/#remove-finished-torrents).
- **Search torrents and usenet before YouTube.** A switch under **Settings → Indexers** (`search.torrents_before_youtube`), off by default. On, an automatic search asks Soulseek, then torrents and usenet, then YouTube, and candidates are scored in the same order.

### Changed

- Updated Mantine, Vite, MailKit, Quartz, the tag library (z440.atl.core) and other packages.

### Fixed

- A manual search shows results from every source. Soulseek could fill the whole list for a well-known song, and torrents that were found were left out.
- A torrent or usenet release whose name lost all its hyphens at the indexer ("Artist  Album (1975)") is no longer refused as another artist's.
- A FLAC with its track or disc total stored under both common names keeps the total when it is tagged.

## [0.1.27] — 2026-12-28

A request page for the people at home, and fixes to YouTube searches, tags and the fingerprint check. Update by pulling `:0.1` (or `:0.1.27`), from `ghcr.io/wulfftech/wondarr` or `docker.io/wulfftech/wondarr`.

**Upgrading from 0.1.26:** one small database migration, applied at start.

### Added

- **Request page.** People at home can ask for a song, an album or an artist's ten most played songs at `/request`, signed in with their own Plex account and without access to the app. Off by default: turn it on under **Settings → Requests**. You approve or decline on the new **Requests** page, or set a person to Auto; each person has a weekly song limit (20 to start with). See [Request page](https://wulfftech.github.io/wondarr/guides/request-page/).
- A notification can listen to **On request**. Health warns while the request page is on and the app itself opens without a login on the home network.

### Changed

- A YouTube search no longer stops at the top result of its ISRC query. YouTube Music answers some ISRCs with an unrelated video, and the song was then never searched for by name.

### Fixed

- A download is no longer refused because the recording AcoustID finds for it names a featured artist of the song and not a main one.
- Every section under **Settings** can be reached in a narrower window; the last ones were cut off.
- A song with a semicolon in its title, artist or lyrics is filed. In a FLAC or Opus file the text was cut at the semicolon, so the tag read-back failed and the import with it.

## [0.1.26] — 2026-12-25

Fixes from a full code review: imports, music videos, search, the queue and the reference library. Update by pulling `:0.1` (or `:0.1.26`), from `ghcr.io/wulfftech/wondarr` or `docker.io/wulfftech/wondarr`.

**Upgrading from 0.1.25:** three small database migrations, applied at start.

### Fixed

- Deleting a song leaves its reference file identified, and adding the same song again links the file back to it. It used to stay identified as nothing for good.
- Compact, refile, moving a song to another library and converting a file keep the lyrics embedded in it, and its cover when none can be fetched; they used to be stripped.
- An import that is cut off by a restart just after it filed its song is picked up where it stopped. A converted file was converted and filed a second time as "(2)", and a song whose library was mounted late was downloaded again.
- A file moved between two mounts appears under its real name only once it is complete. A restart during the copy used to leave a truncated file in the library, or have a good usenet release refused and blocklisted.
- Removing a finished download from the queue can no longer collide with its import.
- A converted download is checked against the artist in its original file name; "Title - Artist.flac" could be refused as another artist's file.
- A YouTube conversion that was interrupted can run again; it used to fail for good.
- A download that can never be checked in time fails after five tries and the next candidate is grabbed; it used to be retried every 15 minutes for ever.
- Refusing a converted download no longer leaves an empty folder behind.
- A failed conversion reports ffmpeg's own error instead of its version banner.
- A reference file tagged with an all-zero MusicBrainz id is identified by its other tags instead of staying Pending.
- An item removed from the queue while Wondarr is asking its source for progress stays removed; it could come back and be imported.
- **Remove file** is refused while the library's folder is not mounted, and waits for a conversion of the same file. It used to forget a file that was still there, or leave the converted copy behind.
- A video in the music video folder is linked to a song only when none of its names says it is another version, a reaction or footage about the video.
- A music video that was being filed when Wondarr restarted is finished after the restart. It used to be left in the folder and later listed as your own file.
- A music video Wondarr downloaded is no longer listed as your own file under another upper- or lower-case spelling, where picking it moved the song's only copy to the recycle bin.
- Matching a music video file that has gone no longer removes the song's current video.
- A downloaded music video can be removed or replaced after the video folder or the layout changed, and the `.nfo` and picture of another video with the same name stay.
- The music video folder cannot overlap a Soulseek or YouTube download folder.
- A song waiting to be imported is no longer pulled into a bundled download, and one left over from a bundle no longer makes the main song's next try follow the wrong blocklist.
- **Missing Search** no longer spends places in its batch on songs that are waiting to be imported.
- `search.max_auto_attempts_per_search` limits the whole search instead of starting again with every retry.
- A scheduled task that could not start on time runs once as soon as it can instead of waiting for its next interval.
- An import list's own Last.fm API key is removed from the logs, as is any `api_key=` in a logged address.
- Setting `log.level` to `Warning` or higher no longer makes Health say the log file is not being written.
- A cancelled request no longer makes later requests to the same music service wait for it.
- A rate-limit error from AcoustID, Cover Art Archive, iTunes, Last.fm or LRCLIB names the service instead of "unknown".
- One damaged line in an import list no longer stops the whole list from being processed.
- A `%` in `youtube.downloads_dir` no longer sends downloads to the wrong folder or makes them fail.
- The selection on the Match page is cleared when the filter or the page changes, and the number selected is shown. A bulk action could reach files that were no longer on screen.
- The Match page's Music videos list goes back to a page that has files when its last page empties.
- Confirming the music video folder waits for the save, so it cannot confirm a folder that is no longer on screen.
- Settings → Library shows the first library after the open one is deleted.
- The song page no longer repeats its metadata and lyrics lookups, and the Library's artist filter drops artists whose last song was deleted.
- Provider settings forms no longer fetch their fields again on every change, and the Soulseek form shows what was stored after a save.

## [0.1.25] — 2026-12-22

Two tagging fixes, a new major version of the tag library, and dependency updates. Update by pulling `:0.1` (or `:0.1.25`), from `ghcr.io/wulfftech/wondarr` or `docker.io/wulfftech/wondarr`.

**Upgrading from 0.1.24:** no database migration and nothing to change.

### Fixed

- Tagging an Opus file removes the tags it came with, such as old ReplayGain values and custom fields; they used to survive.
- Adding ReplayGain to a file without a title no longer writes a temporary file name as its title.

### Changed

- **Dependencies updated:** ATL 8.1.0 (the tag library), MailKit 5.1.1, YamlDotNet 18.1.2, Scalar 3.6.0, TanStack Query 5.108.9, lucide-react 1.94.0, and build tooling (eslint 10.17.0, typescript-eslint 8.76.0).

## [0.1.24] — 2026-12-17

The bundled slskd recovers from a Soulseek login that stays lost, and health reports it. Update by pulling `:0.1` (or `:0.1.24`), from `ghcr.io/wulfftech/wondarr` or `docker.io/wulfftech/wondarr`.

**Upgrading from 0.1.23:** no database migration and nothing to change.

### Fixed

- The bundled slskd is reconnected after 2 minutes logged out of Soulseek and restarted after 5, with longer waits between repeated restarts, and health warns after 2 minutes and errors after 15 instead of staying OK. ([#126](https://github.com/wulfftech/wondarr/issues/126))

## [0.1.23] — 2026-12-16

autopulse as a scan target, Prowlarr indexers picked by tag, and Lidarr's `trackFiles` in the webhook. Update by pulling `:0.1` (or `:0.1.23`), from `ghcr.io/wulfftech/wondarr` or `docker.io/wulfftech/wondarr`.

**Upgrading from 0.1.22:** no database migration and nothing to change. A webhook `Download` body now has a `trackFiles` list beside `trackFile`.

### Added

- **autopulse as a scan target.** Connect it under Settings → autopulse, and Wondarr sends it every folder it changes through autopulse's `manual` trigger, so autopulse can scan Jellyfin, Plex and the rest on another host. ([#125](https://github.com/wulfftech/wondarr/issues/125))
- **The `Download` webhook carries Lidarr's `trackFiles`**, a list holding the imported file, beside `trackFile`, so autopulse's `lidarr` trigger and other Lidarr consumers read it. ([#125](https://github.com/wulfftech/wondarr/issues/125))
- **Prowlarr rows can pick indexers by tag.** Name Prowlarr tags instead of indexer ids, and the row asks only the indexers that carry one of them. ([#124](https://github.com/wulfftech/wondarr/issues/124))

### Changed

- Dependencies updated: Mantine 9.9.1, TanStack Query 5.108.7, MailKit 5.1.0, Quartz 4.10.0, Scalar 3.5.0 and Serilog.Sinks.File 8.0.0.

## [0.1.22] — 2026-12-15

Jellyfin and Navidrome scans, a Deezer preview check for songs AcoustID does not know, Soulseek uploads on Activity, and a fix for FLAC imports failing on the track total. Update by pulling `:0.1` (or `:0.1.22`), from `ghcr.io/wulfftech/wondarr` or `docker.io/wulfftech/wondarr`.

**Upgrading from 0.1.21:** no database migration and nothing to change. The bundled slskd now keeps finished uploads for 7 days and failed ones for a day; before, it kept them all.

### Added
- **Soulseek uploads on Activity.** With sharing on, an Uploads tab lists the files peers are taking from your share, in progress and queued, with a cancel button for each, and the recent finished ones. ([#123](https://github.com/wulfftech/wondarr/issues/123))
- **Jellyfin and Navidrome.** Connect them under Settings → Jellyfin and Settings → Navidrome, and Wondarr asks for a scan after it imports, upgrades, moves, converts or deletes a song, as it already did for Plex. Jellyfin 10.8 and later; Navidrome needs an admin user. Playlists are still created in Plex only.
- **Songs AcoustID does not know are checked against their Deezer preview.** Wondarr looks for the song's 30-second preview inside the downloaded file. A match confirms the song; a clear mismatch marks the file for review, or refuses it with `acoustid.strict` on. It also works without an AcoustID key. Turn it off with `deezer_preview.enabled: false`.

### Fixed
- **FLAC imports no longer fail with "Tag read-back verification failed for: TrackTotal"** when the song's position on its album is unknown. The track total is now written only with a track number, as the disc total already was ([#121](https://github.com/wulfftech/wondarr/issues/121)). Songs it failed are skipped for a week after the failure; to retry them sooner, remove their TrackTotal entries from Activity → Blocklist and search again.

### Changed
- The docs and README say Wondarr is in Unraid's Community Applications, and no longer name Plexamp as a player that reads ReplayGain tags.
- **Dependencies updated:** lucide-react 1.89.0 and Vite 8.4.2.

## [0.1.21] — 2026-12-12

A security and maintenance update: the image now runs on .NET 10.0.16. No new features. Update by pulling `:0.1` (or `:0.1.21`), from `ghcr.io/wulfftech/wondarr` or `docker.io/wulfftech/wondarr`.

**Upgrading from 0.1.20:** no database migration and nothing to change.

### Security
- **.NET 10.0.16** (from 10.0.15) fixes several vulnerabilities in the .NET runtime and ASP.NET Core, among them denial of service through crafted web requests and a fault in TLS certificate authentication on Linux. See [Microsoft's release notes](https://github.com/dotnet/core/blob/main/release-notes/10.0/10.0.16/10.0.16.md).

### Changed
- **Dependencies updated:** the .NET 10.0.16 packages (ASP.NET Core, EF Core, Microsoft.Extensions, the SignalR client and the `dotnet-ef` tool), Serilog 4.4.2 with its Expressions 5.1.1 and Console 6.1.2 packages, Scalar 3.4.4, Mantine 9.9.0, lucide-react 1.87.0, and test and build tooling (Vite 8.4.1, Vitest 5.1.2).

## [0.1.20] — 2026-12-07

Fewer failed Soulseek downloads in the queue, much less traffic to your indexers, and compilation files tagged "Various Artists" no longer refused. Update by pulling `:0.1` (or `:0.1.20`), from `ghcr.io/wulfftech/wondarr` or `docker.io/wulfftech/wondarr`.

**Upgrading from 0.1.19:** no database migration and nothing to change.

### Fixed
- **A "Various Artists" artist tag no longer counts as another artist.** A "Various Artists" artist tag (also "Various Artists - B", "VA", "Varios Artistas" and the like) is no longer taken as another artist: the check falls through to the album artist and the file name, which may now separate artist and title with a spaced underscore (`THE SADDLE CLUB _ WONDERLAND`).
- **A repeat search no longer downloads a torrent's `.torrent` again.** Wondarr keeps the file list of each `.torrent` it read for 24 hours, so searching the same song every few hours stops showing up as hundreds of grabs in Prowlarr and counting against your tracker account.
- The docs favicon and the web app now use the orange lightning-bolt icon as an SVG.
- A failed download of a pushed release now reports the link's status code and reason, never its query.
- **A Soulseek peer that slskd cannot reach is skipped, not recorded as a failed download.** When slskd could not find the peer's address (offline or unreachable) it answered the enqueue with a 500, and Wondarr logged a failed download that never started. The grab now leaves no failed item, the file is not blocklisted, the peer's record notes that it was not there, and the search moves on to its next candidate.

## [0.1.19] — 2026-12-07

Two new features, **Discover** and **music videos**, artist posters and columns on the Library page, Wondarr refusing to fill an unmounted share, and a Prowlarr row that keeps the answers of its good indexers when one is slow. Update by pulling `:0.1` (or `:0.1.19`), from `ghcr.io/wulfftech/wondarr` or `docker.io/wulfftech/wondarr`.

**Upgrading from 0.1.18:**
- **Seven database migrations** (Discover dismissals and music videos) run by themselves at the first start; back up `/config` first, as before any update.
- **Each library folder gets a `.wondarr-library` file.** Wondarr writes it at the first start into every library folder that already holds its files. A library folder that is empty at that moment (or whose share is not mounted) is not marked: a health error names it, and **Settings → Library → This is the right folder** marks it once you have checked it.
- **Music videos are off** until you turn them on under **Settings → Music videos**.
- **A Prowlarr row** whose **Indexer ids** you filled in only to leave a slow indexer out can be emptied again: a slow indexer now costs only its own results.

### Added
- **The Library page can show artists as posters, and group its list by artist.** A **List / Posters** switch beside **Views** and **Columns** shows one card per artist, with a picture, the name and how many of their songs are there and missing; the filters work in both views, and choosing a card opens the list filtered to that artist (**Back** returns to the posters). **Group by artist** puts a heading above each artist's songs. Pictures come from art beside your music (an `artist.jpg`, `poster.jpg` or `folder.jpg` in the artist's folder, then an album's `cover.jpg` or `folder.jpg`, then the cover inside a song file) when **Prefer local covers** is on, which it is by default, and otherwise from Deezer, whose photos are kept in the config folder for 30 days. Wondarr only reads your music folders for this and never writes pictures into them. No database migration.
- **The Library page has a Status column and a column chooser.** Status shows the quality of a song's file, or **Missing**. **Columns** hides and shows columns, including a new **Library** column that is off by default.
- **Discover.** A new **Discover** page suggests songs you don't have, one row at a time. It opens on a mix drawn from a random sample of your library; any song, from the page, the Library's actions menu or the song page, starts a radio of its own. Each suggestion plays a short preview, adds with your usual profile and library, or goes away with **Not interested** (with Undo). Suggestions come from ListenBrainz (no key), Last.fm (when its key is set) and Deezer; what you already have is never suggested. MusicBrainz is asked nothing until you add a song.
- **Music videos.** Off by default; turn it on under **Settings → Music videos** and give it a video folder. A **Music video** column in Library and Wanted, a tab on the song page and a bulk action find a song's video: MusicBrainz' own link to the video first, then an official video from the artist on YouTube Music. A confident match downloads at once as an MKV (best quality up to an optional height cap, never `.webm`) and is checked with ffprobe; anything less lists the candidates for you to pick. Videos go in a folder of their own (Jellyfin, Kodi, Plex Other Videos, with an optional `.nfo` and thumbnail) or beside each track for Plex, where they move with the track through Compact, conversions, moves and upgrades. A scheduled **Find missing music videos** task, off by default, fills gaps with confident matches only.
- **Wondarr no longer fills an unmounted share.** Every library folder now holds a small `.wondarr-library` file, and Wondarr writes into a library only while it is there. When the share a library is on is not mounted, the folder is empty or gone: downloads wait in the queue instead of landing on the host's own disk, the scheduled searches skip the library's songs, Compact, conversions, playlists and Soulseek share rescans wait, and a health error names the library. Everything resumes by itself once the share is back. A library folder you emptied or moved on purpose is confirmed with **This is the right folder** under **Settings → Library**.

### Changed
- **Discover shows the radio seed's cover, flags songs you already have, and pages the "Not interested" list.** A radio's heading now shows the seed song's cover from the API's own answer. A suggestion you already have is no longer left out: it stays in the list and reads **In library**, linking to the song, instead of **Add**; it is matched by MusicBrainz, Deezer or ISRC id, else by artist and title, and does not use up an artist's three places. The API gives each suggestion `inLibrary` and `songId`, and the seed a `coverUrl`. `GET /api/v1/discover/dismissals` is now paged (`page`, `pageSize`, `sortKey` of `date`, `artist` or `title`, `sortDirection`; newest first by default) and answers in the usual `records` and `totalRecords` shape, and the **Not interested** drawer loads it 20 at a time. No database migration.
- **A slow or failing Prowlarr indexer no longer empties the whole Prowlarr row.** The row used to send one search to Prowlarr and wait for every indexer behind it, so one indexer that was down (one took over a minute) made the row give up and throw away the answers of the others. Now Wondarr asks each of Prowlarr's enabled indexers that fits the row's protocol and categories on its own, four at a time, with 20 seconds for each. One that does not answer, cannot be reached or answers with an error is named in the log and left out of that row's searches for 10 minutes, then tried again; the rest still give their releases. When every indexer fails at once (Prowlarr itself being down), none is left out. **Indexer ids**, when filled in, are searched exactly as given. If Prowlarr's indexer list cannot be read, the row searches as before. A restart forgets what was left out. No database migration.
- **Dependencies updated:** Quartz.Extensions.Hosting 4.7.3 (its one migration is for persistent job stores; Wondarr's schedule lives in memory, and Wondarr builds no cron expressions), Scalar 2.19.0, Mantine 9.7.5, @tanstack/react-query 5.107.1 (a count the API sent malformed is now an error, not a cached `NaN`, which made 5.105.2 and later re-render the page header until React stopped it), and test and build tooling (vite, typescript-eslint, user-event, docker/login-action, actions/setup-dotnet).

### Fixed
- **One odd file name in a release no longer stops a whole indexer search or release push.** When matching a release's files to the song ran out of time, the search gave up on every other release of that row and a push was refused with an error. Now only that release is skipped (counted as one that could not be read) and the rest still count. No database migration.
- **A restart no longer leaves a downloaded song stuck as importing when a library scan touches its file at the same moment.** When Wondarr stopped partway through an import and the file had already reached the library, the startup check recorded it without the lock the import itself takes, so a scan of a reference library that released or linked the song's file at that moment made the save fail and left the item importing until the next restart. The startup check now takes the same per-song lock, reads the song's file again before recording, and saves each item on its own, so one item's failure cannot lose the others. No database migration.
- **A folder that is a symlink into another root is now seen as overlapping it.** The checks that keep library folders, reference libraries, the music video folder, the recycle bin and the Soulseek shared folders apart compared paths as written, so a root that was a link (or sat under a linked folder) pointing into another root passed, and Wondarr could then move or delete files it treated as someone else's. Those checks now follow links first; a path that cannot be resolved is compared as written. No database migration.
- **A song stops grabbing a recording it has learned is the wrong one when another copy is named a little differently.** A learned title only stopped files whose whole title was that title, so a song called "Please Come Tonight" still took Phil Collins' "Please Come Out Tonight" from copies named "Phil Collins - Both Sides - 11 - Please Come Out Tonight FLAC" or "111-phil_collins-please_come_out_tonight". A file is now also refused when its title is close to a learned title and closer to it than to the song's own. The album part of a file name is no longer read as its title either (a file in `Storm & Grace (2012)` named "Lisa Marie Presley - Storm & Grace - 02 - …" is not the song "Storm"). A file that passed on a compilation path on its title alone and then failed because its artist tag names another artist, or that you removed with **Remove file…**, now counts towards the compilation limit like one the fingerprint refused. And after the update, Wondarr reads each song's refusals from before 0.1.18 once, at startup in the background, and learns from them what it would have learned then, so a song that was refused the same wrong recording twice or more no longer grabs it again. No database migration.

## [0.1.18] — 2026-11-08

Wondarr stops downloading the same wrong song over and over, and the "Grabbed" notifications that came with each copy stop with it. Update by pulling `:0.1` (or `:0.1.18`), from `ghcr.io/wulfftech/wondarr` or `wulfftech/wondarr` on Docker Hub.

**Upgrading from 0.1.17:**
- **No database migration.**
- **What was refused before the update is not looked at again.** A song keeps learning from its next refused download, so one more wrong copy may be fetched before the repeats stop.

### Fixed
- **Wondarr stops downloading the same wrong song over and over.** The fingerprint check refused each wrong file, but the next search downloaded another copy, and each grab sent a "Grabbed" notification: on one install, 80 copies of Phil Collins' "Please Come Out Tonight" for Phil's "Please Come Tonight" in three days. When AcoustID names a download as a recording with another title, no file with that title is downloaded for the song again, whoever shares it. And when two files on a compilation path ("Various Artists", "VA", "Compilations") that only their title let through turn out to be other artists' songs, that song stops accepting such files without the artist's name, which ends the stream of jazz and rock songs called "Out on a Limb" and "Be My Friend". Both are entries on **Activity → Blocklist** that you can remove.

## [0.1.17] — 2026-11-07

Wondarr no longer fills a song AcoustID does not know with another artist's song of the same title, and **Remove file…** on the song page takes a wrong file away. Also in this release: the fixes from a code review of the whole project. Update by pulling `:0.1` (or `:0.1.17`), from `ghcr.io/wulfftech/wondarr` or `wulfftech/wondarr` on Docker Hub.

**Upgrading from 0.1.16:**
- **No database migration.**
- **With `auth: none`, open Wondarr by a local name, or allow yours.** Wondarr now answers the web UI under `auth: none` only for an IP address, `localhost`, a name without a dot, or one ending in `.local`, `.lan`, `.home.arpa` or `.internal`. If you open it by another name, add that name to `server.allowed_hosts`, or turn off **Only answer local host names** under **Settings → General → Security**. With `auth: forms` nothing changes.
- **Files already in your library are not checked again.** A song AcoustID did not know may hold someone else's song of the same title: its **File** tab shows no verified fingerprint. Use **Remove file…** on its page to take the file away, and Wondarr looks for the song again.

### Added
- **Remove file… on the song page takes a wrong file away from its song.** The file and its lyrics file go to the recycle bin, the song is missing again so the next search looks for it, and the download it came from is blocklisted for the song unless you untick that. The dialog can start a search straight away. A reference library's file, or a copy adopted from one, is never removed. The API is `DELETE /api/v1/song/{id}/file?blocklist=true`.

### Changed
- **With `auth: none`, Wondarr answers the web UI only when it is opened by a local name.** Otherwise a page on the internet could point its own domain at your Wondarr (DNS rebinding), read the API key from `/initialize.json` and use the whole API. A local name is an IP address, `localhost`, a name with no dot, one ending in `.local`, `.lan`, `.home.arpa` or `.internal`, or a name in `server.allowed_hosts`; any other name gets a short page saying which name was used and what to do. If you run with `auth: none` and open Wondarr by a name that is not local (such as `wondarr.ad.example.com`), add that name to `server.allowed_hosts` or turn off **Only answer local host names** under **Settings → General → Security** (`server.require_local_host: false`; the switch shows only with `auth: none`). Tools that send the API key (Prowlarr, autobrr and the like) work under any name, and `forms` and `external` are unchanged.

### Fixed
- **A song AcoustID does not know is no longer filled with another artist's song of the same title.** Such a file passed on its length alone, and same-titled songs are everywhere: on one install, 11 of 16 files imported that way were someone else's (Artur's "Wonderland" for The Saddle Club's, a Deep House "Money (Can't Buy)" for "Money Can't Buy"). The file now has to name the song's artist in its artist or album-artist tag, or failing those in its file name. One that names another artist is refused and the next candidate is tried; one that names no artist at all is imported marked for review, or refused with `acoustid.strict` on. The same applies when no AcoustID key is set. Files already in your library are not re-checked.
- **One word of an artist's name no longer counts as the artist.** "Penny To The Grave" by The Miles Away Club passed for The Saddle Club's "When the Penny Drops" on the word "club". A candidate now needs the whole name, or a shorter form of it that adds no other words, such as "Beethoven" for Ludwig van Beethoven.
- **A file on a compilation path that names another artist is no longer downloaded.** On a "Various Artists", "VA", "OST" or soundtrack path, a file whose title matched the song's in full skipped the artist check, even when its own name named someone else (`18 The Cryan Shames - Sugar and Spice.flac`). Each one was downloaded and then refused by its fingerprint.
- **The same wrong file from another Soulseek user is skipped.** When AcoustID identifies a download as a different recording, its folder and file name are blocklisted for the song too, so the same rip shared by someone else is not downloaded again. The entry shows on **Activity → Blocklist** and can be removed there.
- **A search whose every download was refused now counts as fruitless.** Any grab reset the re-search wait, so a song whose downloads were all refused, or failed to import, was searched again at the shortest interval and downloaded more wrong files. Such a run now lengthens the wait like a search that found nothing.
- **A file that fails tagging is skipped for a week, and the log says so.** It ended the run as before, but the next search grabbed the same file again, three times in two days on one install, and nothing above Debug level said why. The failure is now a Warning, and that one file is blocklisted for the song for 7 days.
- **An MP3 import no longer prints a stack trace to the log.** Stripping the old tags asked the tag library to remove a tag system MP3 does not have; it carried on, but printed "The method or operation is not implemented" with its stack trace on every MP3.
- **An email the mail server turns away for now is sent again.** A temporary refusal (an SMTP 4xx reply, such as greylisting or a rate limit) is retried once after 20 seconds. Two immediate notifications were lost to a 450 that way.
- **Settings → YouTube saves a 44.1 or 48 kHz sample rate.** Choosing either answered 400 and nothing was saved, and a rate already stored showed as "Keep", so saving any other field on the page reset it. The page now sends and reads the rate as a number.
- **Interactive search runs once per open.** It re-ran the Soulseek search whenever the queue changed or the connection reconnected, which swapped the results out from under you and spent the shared search budget, and a grab waited for that re-run before it finished. Opening the search runs it once.
- **A song's page shows a blocklisted item and a grab at once.** Removing an item with "blocklist" on the song page's **Queue & blocklist** tab left the Blocklist table below it saying "Nothing is blocked", and a grab from the song's interactive search left no "grabbed" row in its **History** tab, until you left the tab and came back. Both lists now refresh straight away.
- **Changing a reference library's folder keeps its songs.** After remounting a share at a new path, every song the library owned still pointed at the old one: a file you then deleted never freed its song, and Adopt skipped everything. The owned songs' paths now move with the folder, and a file that is not at the new path goes through the usual wait for a missing file.
- **A song with a second copy of its recording keeps a file.** Skipping a reference file, accepting a different song for it, or a rescan finding that it belongs to another song could leave a song that had a second copy of the recording with no file at all. The song's file now follows the second copy.
- **A reference file overwritten with a broken copy no longer keeps its song for good.** When the file is still unreadable on a later scan and was last written more than 24 hours ago, the song lets go of it. That is the wait a missing file gets, so a copy still in progress, or one failed check, does not count. The song follows a second copy of the recording if there is one, and is wanted again if not.
- **A pasted or synced list no longer stops at a bad line.** A Deezer track with an ISRC in an odd shape (hyphens, or too short), or a line that was the all-zero MusicBrainz id, left the list due and failing at the same line every run. A hyphenated ISRC is cleaned up before the lookup and an invalid one skips the ISRC lookup. The all-zero id is reported as not supported. Any line a lookup refuses is marked failed and the rest of the list carries on.
- **An upgrade or a renamed download that was in flight when Wondarr stopped is picked up on restart.** An automatic upgrade that replaced a song's file at the same path, with Wondarr stopped before it saved, was never recorded: a second download was grabbed and filed over it, and the song never showed the upgrade. A YouTube download renamed to `.ogg` (Opus container set to ogg) and stopped mid-check made the restart look for the old `.opus` name, fail the import and download the song again, leaving the `.ogg` behind. Restart recovery now recognises the upgraded file and records it, and the rename is saved straight away so the import resumes from the renamed file.
- **An import whose finished download cannot be removed keeps the library copy.** When the downloads folder was on a different file system and Wondarr could not delete the finished download after copying it into the library (the file was busy, or Wondarr could not write to the download folder), the import failed and left an untracked copy in the library that Plex scanned. Wondarr now records the copied file as the song's, keeps it in place and leaves the replaced file in the recycle bin. A half-written copy left that way is deleted and the download kept.
- **A replaced file stays in the recycle bin for `import.recycle_bin_cleanup_days`.** When Wondarr could not set the time on a replaced file it moved there (the library files belong to another user), the next daily Housekeeping deleted that file within a day. The recycle bin now replaces such a file with its own copy, so the retention starts when it was recycled. If that copy fails too, the log says the file may be removed at the next cleanup.
- **One stuck sign-in no longer blocks everyone else.** Two slow or half-sent `POST /login` requests took both password-check slots and made every other sign-in, the owner's included, fail with "Wondarr is busy checking other sign-ins". Only the password check itself is now limited to two at a time, and a login form over 8 KB is refused (413).
- **A page number far past the end returns an empty page.** For example `?page=2147483647` made the API behind the **Logs** page (`/api/v1/log`) answer 500, and the other lists returned page 1's rows. The page number in the response is capped at 2147483.
- **The slskd webhook refuses any request that carries a proxy header.** That is `X-Real-IP`, `Forwarded`, `Via` and the rest, not only `X-Forwarded-For`. A reverse proxy on the Wondarr host could otherwise let internet traffic past the loopback check.
- **The Docker health check follows a changed port.** With `server.port` in `config.yml` or `APP__SERVER__PORT` set to anything but 1077, the container showed `unhealthy` for ever though Wondarr was running, so `depends_on: service_healthy` and health badges treated it as down. The check now uses the port you set (the environment variable first, then `config.yml`) and, with a specific `bind_address`, probes that address.
- **A Usenet post with a huge file subject no longer fails the whole song search.** A subject thousands of characters long (a broken or hostile indexer) made the file-name regex time out; the timeout was not caught, so the search lost the candidates other sources had found, a grab of that post failed on every retry (spending the indexer's daily NZB quota each time), and a pushed release answered 500. Subjects over 512 characters are now read as having no file name, and a timeout while reading an NZB counts that release as unreadable. The search keeps its other results.
- **A Usenet download that SABnzbd saved under another name is imported.** A Windows SABnzbd replaces characters the file system forbids, such as `?` or `:`, so Wondarr found nothing in the finished folder, deleted the job and its folder, and did not blocklist the post, so the next search downloaded it again. Wondarr now looks for the song in the finished folder with the matcher before giving up, and imports it when found. When the folder holds audio but not the song, the item fails and the post is blocklisted.
- **A Soulseek file name with a long or foreign-script number no longer drops the search.** A 10-or-more-digit number between dashes (a catalogue number or timestamp, as in `Artist - 9999999999 - Title.mp3`), or a year or track number written in another script's digits (Arabic-Indic, for example), made the file-name parser throw. That dropped every candidate of the search query it came back for, and could fail a torrent grab or a reference-library scan. Such a number is now read as plain text, not a track number.
- **An automatic search no longer stops at Soulseek when every file is from a peer on cooldown.** When every acceptable-looking file came from a peer with two failures in 24 hours, YouTube and the indexers were never asked, and the song ended "no acceptable candidate" with a longer wait. The peer's standing is now taken into account before deciding whether to ask the next source.

## [0.1.16] — 2026-11-03

A setting for installs whose music and downloads are not mounted at `/data`. Update by pulling `:0.1` (or `:0.1.16`), from `ghcr.io/wulfftech/wondarr` or `wulfftech/wondarr` on Docker Hub.

**Upgrading from 0.1.15:**
- **No database migration.** The one new setting, `WONDARR_MEDIA_ROOT`, is off unless you set it, and an existing library keeps its root when you do.

### Added
- **`WONDARR_MEDIA_ROOT` moves the default music and download folders.** Set it when your music and downloads are mounted somewhere other than `/data`, for example `/storage` alongside DockSTARTer's other apps. The library a new database starts with is created at `<root>/music`, and the defaults move to match: the Soulseek share, slskd's download and incomplete folders, yt-dlp's download folder and `import.container_staging_path`. A path set in `config.yml`, by an `APP__` variable or in the web UI is used as it is, and an existing library keeps its root. Unset, nothing changes.

## [0.1.15] — 2026-10-27

Fixes for reference libraries and for torrent and usenet searches on a busy machine, dependency updates, and the image on Docker Hub. Update by pulling `:0.1` (or `:0.1.15`), from `ghcr.io/wulfftech/wondarr` or now `wulfftech/wondarr` on Docker Hub.

**Upgrading from 0.1.14:**
- **No database migration, no new settings.**

### Added
- **The image is on Docker Hub too**, as `wulfftech/wondarr`: a mirror of `ghcr.io/wulfftech/wondarr` with the same tags and digests, copied once a release has passed its checks. It's for the NAS container apps and guides that only search Docker Hub.

### Fixed
- **A torrent or usenet search no longer fails on a busy machine.** Finding the song's file inside a release's file list ran four name patterns with a 100 ms limit, and that limit counts time spent waiting for the CPU: on a loaded server an ordinary name could run out of time, and the whole indexer search failed. They now get the 1 s every other name parser has.
- **A song whose reference file is let go of keeps a library copy imported at that moment.** A reference scan lets go of a song whose file has been missing for a day, and Skip in the Match queue does the same, so that the song is wanted again. If an import of that song (a grab, a Replace, or an upgrade of a file below the cutoff) recorded its new copy in the instant between the release reading the song's file and deleting it, the delete took the new copy's record with it: the file stayed in the library while the song looked missing. A release now deletes the song's file record only while it still points at the reference file, and does so in the same commit that updates the reference file's row. No migration.
- **A library copy imported while a reference library changes the song's file keeps its record.** Three more steps read a song's file record and wrote it back later: a scan pointing a song whose file went missing at a second copy, identification refreshing a changed reference file or following a renamed one, and deleting a reference library. An import of that song recorded in between could have its library copy pointed back at the reference file, or deleted by the library delete: the file stayed in the library, unrecorded. Each now writes the record only while it is still the reference file it read, in the same commit as the rest of its changes. No migration.
- **An import no longer fails with "recording it failed" when a reference library changed the song's file meanwhile.** The import read the song's file when it started and recorded over it at the end. If a reference scan let go of the song's reference file in between, the record failed and the new file stayed in the library unrecorded (a restart does not pick up a failed import); if identification linked a reference file to a song that had none, the record collided with it. The import now reads the song's file again when it records, under the database's write lock: a file record that has gone is added again, and a reference file linked since is replaced, as any grab replaces a reference file. No migration.

### Changed
- **Dependencies updated:** .NET 10.0.14 servicing (ASP.NET Core, EF Core, Microsoft.Extensions, the SignalR client and the `dotnet-ef` tool), ATL 7.19 (the tag library: a FLAC file with a malformed comment length can no longer hang a reference scan, and an MP3's comment language is kept when tags are written), MailKit 4.18.2, Scalar 2.18.3, Mantine 9.7.3, react-router 8.5, @tanstack/react-query 5.104.5, and build tooling (typescript-eslint, postcss, docker/login-action).

## [0.1.14] — 2026-10-22

Songs MusicBrainz does not have can now be added there from the Match queue, and the file is settled when MusicBrainz sends you back. Update by pulling `:0.1` (or `:0.1.14`).

**Upgrading from 0.1.13:**
- **No database migration, no new settings.**

### Added
- **Add to MusicBrainz, from the Match queue.** For a song MusicBrainz does not have (one released only on YouTube, say), the review drawer's **Add to MusicBrainz…** opens MusicBrainz' release editor in a new tab with the song filled in as a digital single: the title, the artist and the file's length, plus a YouTube link if you give one. **Read video** fills in the upload date from the link while the YouTube source is on. You link or add the artist, check the rest and submit under your own MusicBrainz account; MusicBrainz then sends you back to Wondarr, which settles the file with the new release. Wondarr never edits MusicBrainz itself.

## [0.1.13] — 2026-10-22

Reference libraries now spot likely YouTube rips and can have any of their files replaced by a better copy: **Replace** in the Match queue, or **Replace files below the cutoff** on a reference library. Update by pulling `:0.1` (or `:0.1.13`).

**Upgrading from 0.1.12:**
- **An additive migration** adds three columns and, from what earlier scans stored, flags the likely YouTube rips already in your reference libraries and re-rates their files OPUS-160. A song owned through a reference file is still never searched for until you ask.
- **Adopt libraries:** the copies of likely rips are re-rated too. They are ordinary library files, so the scheduled Upgrade Search starts looking for better copies of them, as it does for any library file below its cutoff.

### Added
- **Likely YouTube rips in reference libraries.** YouTube serves its audio at 48 kHz, while CDs and download stores use 44.1 kHz, so a reference file that is lossy at 48 kHz is flagged a **likely YouTube rip** and rated no better than OPUS-160, the quality of a YouTube download, even when it was re-encoded to a high-bitrate MP3 (by bitrate alone such a file rated MP3 V0). The Match queue shows a **Likely YouTube rip** badge and the sample rate, and **Only likely YouTube rips** narrows it to them; the reference library table counts them. A lossless file at 48 kHz is never flagged.
- **Replacing reference files with better copies.** **Replace** in the Match queue (and **Replace selected**) accepts the recording and searches for a better copy now when the file is below its cutoff; a reference library's new **Replace files below the cutoff** setting (off by default) lets the scheduled Upgrade Search and **Wanted → Cutoff Unmet** treat every song held by one of its files like a library song. The copy goes into the managed library and the song points at it; your file is never written, moved or deleted. Before this, a reference-owned song was never searched for.
- **Replaced by a library copy**, on Settings → Reference libraries, lists the reference files whose song now uses a library file, with both qualities and a button that copies their paths, so you can delete them (a file that rates higher than its library copy is marked and left out). A deleted replaced file never counts towards the "share not mounted" warning, and its row is dropped after 24 hours.
- **A replacement an interrupted import had already placed is recorded after a restart**, as for any other song, instead of being downloaded again.

## [0.1.12] — 2026-10-21

Dependency updates only: Quartz 4.6, Microsoft.Extensions.Http.Resilience 10.11, Mantine 9.7.2 and TanStack Query 5.104.3, with newer test and build tooling. Nothing you see or set changes. Update by pulling `:0.1` (or `:0.1.12`).

**Upgrading from 0.1.11:**
- **No database migration, no new settings.**

### Changed
- **Dependencies updated:** Quartz.Extensions.Hosting 4.6.0 (its database migrations are for persistent job stores; Wondarr's schedule lives in memory, so nothing changes), Microsoft.Extensions.Http.Resilience 10.11.0, Mantine 9.7.2, @tanstack/react-query 5.104.3, and test and build tooling.

## [0.1.11] — 2026-10-21

The feedback button now needs a GitHub token, and the token can be added in the web UI: **Settings → General → Contribute with feedback** shows how to make one, tests it and stores it. Update by pulling `:0.1` (or `:0.1.11`).

**Upgrading from 0.1.10:**
- **No database migration, no new settings.** Without `feedback.github_token` the header no longer shows the feedback button; with it (or `APP__FEEDBACK__GITHUB_TOKEN`) nothing changes.
- **Use a classic token with `public_repo`** unless you own or collaborate on `wulfftech/wondarr`: GitHub lets fine-grained tokens open issues only where their owner can push.

### Changed
- **The feedback button shows only once a GitHub token is set**, and the token can now be added in the web UI: **Settings → General → Contribute with feedback** walks through making one (a classic token with the `public_repo` scope; GitHub lets fine-grained tokens open issues only on repositories you own or collaborate on), stores it in `config.yml` without ever showing it again, and **Test** asks GitHub whether it is accepted and has that scope, without opening anything. Saving or removing the token adds or removes the button at once. A token set by `APP__FEEDBACK__GITHUB_TOKEN` stays read-only there (set but empty, the card says to remove it, because it would hide a token saved here). The card says what the scope allows: `public_repo` can change any of your public repositories, Wondarr only opens issues with it, and the token is stored as plain text in `config.yml`. A token is checked at most 10 times every 10 minutes, and only one GitHub accepts is treated as a secret in the logs. No migration.

### Fixed
- **The browser no longer offers to fill a saved password into a key field** on Settings → General (the AcoustID and Last.fm keys, and the new GitHub token). The fields asked for no autofill in a way browsers ignore on password fields, so a saved Wondarr login password could land in one and be sent to that service as a key; they now ask the way browsers honour. No migration.

## [0.1.10] — 2026-10-20

A feedback button in the header turns a bug report or an idea into a GitHub issue. Update by pulling `:0.1` (or `:0.1.10`).

**Upgrading from 0.1.9:**
- **No database migration.** One new, optional setting: `feedback.github_token` (environment `APP__FEEDBACK__GITHUB_TOKEN`). Without it the button hands you GitHub's issue form, filled in, to submit yourself; with it Wondarr opens the issue for you. See [Configuration → feedback](https://wulfftech.github.io/wondarr/reference/configuration/#feedback).

### Added
- **A feedback button in the header**, beside the theme toggle. It opens one text box, Bug or Idea, and sends it with the page you are on and the Wondarr version. Every submission is written to the log first. With `feedback.github_token` set (`APP__FEEDBACK__GITHUB_TOKEN`; a GitHub token that may open issues on `wulfftech/wondarr`), Wondarr opens the issue itself, labelled `bug` or `enhancement`, and links it. Without a token, or when GitHub refuses the token, is rate limiting or cannot be reached, the dialog links GitHub's new-issue form with everything filled in, and you press Create there. Known secrets (the API key, indexer and client keys, tokens) and home folders are removed from what goes to the public issue. The request is never retried; when GitHub took it but did not answer, the dialog says the issue may exist and links the issue list. GitHub's rate limit and `Retry-After` are honoured, and Wondarr opens at most 5 issues every 10 minutes. No migration.

## [0.1.9] — 2026-10-18

Reference libraries forgive a few bad MP3 frames, and the usenet indexer pause from 0.1.8 now covers grabs and pushed releases too. Update by pulling `:0.1` (or `:0.1.9`).

**Upgrading from 0.1.8:**
- **No database migration, no new settings.**
- **Reference files that were "unreadable" get another look on the next scan.** A file that plays through but has a few bad frames (at most about 20 lines of decode errors, with at least 98 % of it decoding) is now identified and, in adopt mode, adopted like any other. Downloads are checked as strictly as before.
- **A grab from an indexer that is pausing NZB downloads ends that song's search run.** Nothing is blocklisted; the song is searched again later.

### Changed
- **Dependencies updated:** Quartz.Extensions.Hosting 4.5.1 (4.4 code runs unchanged; no schema change).
- The repository no longer carries internal planning and research notes; public docs no longer cite them.

### Fixed
- **Soulseek no longer searches for a pseudo-album as if it were an album.** The "artist + album" query was skipped only for an album literally titled "Singles", so a Singles album you had renamed, or the library-wide compilation album, still cost a wasted search (it never picked a wrong file). The query is now left out whenever the song's album is a pseudo-album by kind, whatever its title; a real album that happens to be titled "Singles" is searched. A search request that carries no kind (one stored by an older version) keeps the old title check. YouTube builds no album query, so it is unchanged. No migration.
- **A grab no longer asks an indexer that is cooling down for an NZB, and a refusal during a grab starts the cool-down.** Only searches knew the cool-down. A grab of a post whose NZB was not kept in memory still downloaded it, and when the indexer answered 429 or 403 (or its limit message) the grab failed without cooling the indexer down, so the next search spent more downloads. Now such a grab fails at once, without a request, with "*indexer* is cooling down until *time* after refusing NZB downloads", and the post is not blocklisted: the post is fine, the indexer is resting. The grab run for that song ends there, as it does for any failure that is the source's own bad moment, instead of failing the indexer's remaining posts one by one; the song's own backoff tries again. A refusal during a grab starts the cool-down exactly as a search's does. A post whose NZB is kept is grabbed as before. A pushed release names no indexer row, so it has no cool-down. No migration.
- **A grab and a search that need the same NZB at once download it once.** The searches already shared one download per post; a grab now joins it (or is joined by a search, or by another grab) instead of making a second request against the indexer's daily quota. No migration.
- **A pushed usenet release is no longer retried on a 429.** The link of a pushed NZB is an NZB download like an indexer's, so a spent quota is answered once instead of being retried. Pushed torrents are retried as before. No migration.
- **A failed NZB download is retried once, after at most 5 seconds.** This covers a 5xx, a 408, a dropped connection and a timeout. A 502 or 503 with a long `Retry-After` used to be waited out inside the retry handler, held the search or the grab until the 30-second request timeout and ended as "The indexer could not be reached.", with no status; now the download is asked a second time after the shorter of the header and 5 seconds, and a second 5xx is reported as the indexer's own answer ("The indexer answered 503."). Before, a download could be asked three times. Searches and capability requests are retried as before. No migration.
- **A reference file with a few bad MP3 frames is scanned instead of being left unreadable.** The decode check treated any ffmpeg error as "does not decode", which is right for a download (a damaged one is replaced) but not for your own files: the live check left `Eddie Grant - Electric Avenue.mp3` (6 bad frames) and `Supertramp - Give A Little Bit.mp3` (1 bad frame) unreadable, although both play to the end. A reference scan now puts up with a file that fails the strict decode when ffmpeg, told to skip past bad frames, writes at most 20 error lines (a bad frame is two or three) and gets through at least 98 % of the length ffprobe measured; it then goes on to identification like any other file, the scan logs "decodes with N errors … scanned anyway", and the file's row says "Decodes with N errors" until identification replaces it. A file with more damage than that, a damaged file that also ends early, and a file with no audio stream stay unreadable. Downloads, imports, conversions and upgrades are as strict as before. Adopt mode copies such a file as it lies. An unreadable file that now passes is picked up by the next scan without being touched. So that such a file can be fingerprinted too, the fingerprint step now has a second try: fpcalc reads a file straight through and gives up at the first bad frame, so when it cannot fingerprint the start of a file, Wondarr cuts the same window out with ffmpeg (which skips bad frames) and fingerprints that. A file fpcalc could read is fingerprinted exactly as before. No migration.

## [0.1.8] — 2026-10-17

Usenet, hardened after a second round of live tests against DOGnzb and SABnzbd: a song no longer fails because SABnzbd renamed its file, an indexer whose daily NZB limit is spent is left alone instead of being tried by every search, an indexer's Test proves the account can search, and keys are kept out of indexers' refusals in their encoded forms too. Update by pulling `:0.1` (or `:0.1.8`).

**Upgrading from 0.1.7:**
- **No database migration, no new settings.**
- **An indexer's Test now runs one real search.** An indexer that passed before can now fail with its own reason, for example a free account that may read caps but not search ("You need to be a premium member to use the API"). Such an indexer never returned results, so nothing that worked stops working.
- **An indexer that refuses NZB downloads is paused for them.** For as long as it asks (`Retry-After`, at most 24 hours) or else an hour, Wondarr still searches it but reads no new NZBs from it, so its posts whose NZB was not already read are left out of the results; this is logged. The pause is kept in memory only: a restart forgets it.
- **SABnzbd's "Deobfuscate final filenames" can stay on.**

### Fixed
- **An indexer that has refused NZB downloads is left alone for a while, not tried again by every later search.** The live run that spent DOGnzb's 10 daily downloads kept making one to four doomed downloads in every search after it. Now a refusal (its limit message, an account error, HTTP 429 or 403) starts a cool-down: for what the indexer's `Retry-After` asked (when it is more than zero), at most 24 hours, else 1 hour. While it lasts, searches still ask that indexer for releases but read none of its NZBs. Its posts are left out of the results unless their NZB is already kept in memory (a kept NZB is still read), and Wondarr logs once per search that the indexer is cooling down until a time (in the server's local time, with its UTC offset); when the source found nothing else, the search message says so too ("DOGnzb is cooling down until 14:05 UTC+00:00 after refusing NZB downloads"). The cool-down is kept in memory: a restart forgets it. No migration.
- **A 429 to an NZB download is no longer retried.** Indexers answer a spent quota that way, so each retry was another doomed download, and a long `Retry-After` outlasted the 30-second request timeout and ended as "could not be reached", which never cut the indexer off. The 429 now goes straight to the search, which stops reading that indexer. Searches and capability requests are retried as before, and so is a 5xx on a download. No migration.
- **A Prowlarr row is no longer cut off whole when one of its indexers refuses.** The cap of 8 NZBs per search, the refusal and the cool-down are now kept per indexer behind the row ("Prowlarr (DOGnzb)"), so the others keep being read and the message names the one that refused. A plain Newznab row is unchanged. No migration.
- **Two searches that need the same NZB at once download it once, and the cap of 8 cannot be overshot.** An NZB kept in memory that expired or was pushed out while a search was running used to be downloaded on top of the 8 the search had planned; each read now checks the cache, the refusal, the cool-down and the cap again at the moment it starts, and a slot is only used up by a real download. No migration.
- **A usenet song no longer fails because SABnzbd's "Deobfuscate final filenames" renamed its file.** SABnzbd treats an all-lower-case scene name with fewer than three spaces, dots and underscores as obfuscated, so after Wondarr trimmed a post to one track, SABnzbd renamed that track to the job's name (`102-norah_jones-seven_years.flac` became `<job>.flac`). Wondarr looked for the listed name only, reported "The song is not in the downloaded post.", removed the job and moved on to the next candidate, so whether a song imported depended on how many words its title had. Wondarr now takes `<job name>.<extension>` (the job's name as SABnzbd reports it, or the finished folder's name, with the listed file's extension) when the listed name is missing, and logs "SABnzbd renamed … to …; using it". It leaves the file alone when another queued song of the same job lists that name, and the import still checks the file's length and fingerprint, so a wrong recording fails as before. Posts without a file list are unchanged. There is no need to switch the option off. No migration.
- **The first-login page says why it refuses a caller on your own network.** Opening Wondarr by an internal domain name such as `http://wondarr.ad.example.com:1077` with no login yet showed "Create it from a device on the same network as Wondarr", although the browser was on that network: the name, not the address, was what Wondarr did not trust (a name must be an IP address, `localhost`, a name with no dot, one ending in `.local`, `.lan`, `.home.arpa` or `.internal`, or listed in `server.allowed_hosts`). The page now tells the two cases apart. For a name it does not trust, it names the one you used (without the port) and says to open Wondarr by its IP address or a `.lan`/`.local` name, or to add that name to `server.allowed_hosts` in `config.yml` and reload. A caller that is not on a local network, or comes through a reverse proxy, gets the old text. The rule for who counts as local is unchanged. No migration.
- **A RAR or obfuscated post named with dots is matched to the song's album.** `Norah.Jones.-.Come.Away.With.Me.24bit.192Khz.hdtracks.FLAC` was turned away as a title mismatch for a song on *Come Away with Me*. The name has one hyphen, so the album and its tags sat in one field, and only a whole hyphen-separated field was compared with the album. Wondarr now also takes the album as a run of whole words anywhere after the artist. An album of one short word (under six letters, like "Love" or "1") is still only matched as a whole field, since it would be in half the names there are. The artist's own part of the name no longer counts as the album, so an album named like its artist (Boston's "Boston") stops matching every release by that artist. A version word still decides the version: `Norah.Jones.-.Come.Away.With.Me.Live.2003.FLAC` is the live album, not the studio one. No migration.
- **A real album that only Deezer knows is no longer treated as "Singles".** The indexer search took an album with no MusicBrainz release id for a pseudo-album and dropped it from the albums a post may be named after. The search and the decision now carry the album's kind instead. A pseudo-album ("Singles", or the library-wide title of the compilation policy) is never an album a release is named after, and is not a release to search for when MusicBrainz knows nothing of the song. No migration.
- **A Torznab or Newznab indexer's Test now runs a real search, and shows the indexer's own reason when it refuses one.** The Test only read the indexer's caps, and some indexers answer caps without looking at the key: NZBFinder passed the Test on a free account while every search failed with HTTP 401 and `<error code="102" description="You need to be a premium member to use the API"/>`. Now, after the caps, the Test sends one search for a single result (`t=search&q=test&limit=1` with the row's categories; an indexer whose caps offer no text search gets the request a normal search would send instead). No results is a pass; a refusal, an error answer or an answer that is not XML fails the Test with the indexer's words. Nothing is downloaded, so no NZB quota is spent. Separately, when an indexer refuses a request (caps, Test or a real search) with an error status and an `<error code= description=/>` body, the message now carries the indexer's code and description, for example "The indexer rejected the API key (102: You need to be a premium member to use the API).", instead of only "The indexer answered 401." A status without such a body keeps its old message. An error answered with HTTP 200 shows its code too. Prowlarr and Gazelle indexers are unchanged. No migration.

### Security
- **A key with a reserved character is now redacted from the log and from an indexer's refusal in its percent-encoded and HTML-encoded forms too.** An indexer that refuses a request often quotes its URL or query back (`…&apikey=ab%2Bcd%3D…`) or answers with an HTML page, and Wondarr shows that text to the user and writes it to the log. A secret (API key, password, token) containing `+`, `/`, `=`, `&`, a space or a similar character used to be removed only as it was typed, so its encoded form got through. Wondarr now also removes it percent-encoded (upper- and lower-case hex, `%20` or `+` for a space), HTML-encoded, and as the JSON log writes each of those. The indexer's answer to an NZB link is now read up to 8 KiB (it was 1 KiB) and redacted whole before the 200 characters that are shown are cut, so a key that straddled the old cut can no longer leave half of itself in the text. No migration.

## [0.1.7] — 2026-10-15

The usenet release: real music posts now go from the indexer through SABnzbd into the library, checked live against DOGnzb and SABnzbd 5.1.3 (scene file names, upper-case PAR2 files, RAR and obfuscated posts, posts trimmed to the one track the song needs). Wondarr also spends far fewer of an indexer's daily NZB downloads, cleans up what downloads leave behind, and no longer fails two adds by the same new artist. Update by pulling `:0.1` (or `:0.1.7`).

**Upgrading from 0.1.6:**
- **No database migration.**
- **Leftover folders are cleaned up by default.** After an import Wondarr now deletes the folder of a usenet job it added, and its own `wondarr/<id>` download folders even when something is left in them. Torrent data is never touched. To keep the old behaviour, switch off **Settings → Download clients → Clean up leftover folders** (or set `import.clean_leftover_folders: false`).
- **Usenet:** a post trimmed to the wanted track now downloads without its Par2 repair data (a damaged article is caught by the import's decode check instead). A SABnzbd category whose folder ends in `*` gets no folder cleanup.

### Added
- **A setting to clean up what a download leaves behind (`import.clean_leftover_folders`, on by default).** After an import, Wondarr now removes the folder of a usenet job it added, and its own per-grab download folders (the Soulseek, YouTube and container staging folders, always named `wondarr/` and 32 lower-case hex digits) even when a partial or a cover is still in them; before, those folders went only while they were empty. A torrent's data is never touched: it stays as long as the client has the torrent, seeding included. Switch it off on **Settings → Download clients** ("Clean up leftover folders") or in `config.yml`; with it off Wondarr behaves as before. A value set with `APP__IMPORT__CLEAN_LEFTOVER_FOLDERS` shows as read-only in the UI. No migration.

### Changed
- **Dependencies updated:** Scalar 2.18.0, Quartz.Extensions.Hosting 4.4.0, Mantine 9.7.1, @tanstack/react-query 5.104.1, lucide-react 1.55.0, and test and build tooling.
- **Wondarr spends far fewer of a usenet indexer's daily NZB downloads, and says when the limit is reached.** One search used to read up to 8 NZBs per album (24 in all) to look inside the posts, then download a grabbed post's NZB again: a free DOGnzb account (10 a day) was gone after a single interactive search. Now a search reads at most 8 NZBs from each indexer in total, the posts that name a quality first and then the most grabbed, and the grab, a later search and a pushed release's grab reuse an NZB that was already read (kept in memory for 6 hours, up to 64 NZBs and 16 MB; a kept NZB costs no download and takes no slot of the 8). When an indexer answers a download with its limit message, an error about the account or its limits, or HTTP 429 or 403 (an error about a single removed post only skips that post), Wondarr stops reading from that indexer for the rest of the search, still reads the others, and shows the indexer's own words, such as "DogNZB: You already reached your daily restriction of 10 downloads.", in the interactive search and the run's history. A grab the indexer refuses that way now fails with the same words instead of handing SABnzbd something that is not an NZB. Torrents are unchanged. No migration.

### Fixed
- **A usenet post that Wondarr trims to the wanted track no longer fails in SABnzbd with "Repair failed, not enough repair blocks".** Most music posts carry a Par2 repair set that describes every track of the album. Wondarr deleted the other tracks but left the Par2 files, so SABnzbd tried to rebuild the deleted tracks and failed the job seconds after it started. Now the Par2 volumes and the `.sfv` file go with the unwanted tracks, and only the wanted track and small extras such as the `.nfo` and the cover image are downloaded. A trimmed post therefore downloads without repair data: a damaged article in the wanted file is caught when Wondarr checks the file at import, not repaired. A post that loses no track keeps its Par2 files, and RAR or obfuscated posts are still downloaded whole. No migration.
- **A song filed under "Singles" can use a RAR or obfuscated post of its real album.** A lone song in the Plexamp preset is filed under the pseudo-album "Singles", which no release is named after, so a post whose files cannot be listed before the grab (a RAR set, obfuscated names) was turned away as a title mismatch even when it was the song's own album. Wondarr now judges such a post against the album of the MusicBrainz release it searched for (for example "Come Away With Me"), and against the album the song is filed under unless that is "Singles". Another album by the same artist, another artist and various-artists sets are still turned away, and a release named after the song's real album is not taken for a live or remix version because its name has the word "Live" in it (`Hole-Live_Through_This`). No migration.
- **Usenet posts with scene file names, upper-case `.PAR2` files, and RAR or obfuscated posts can now be grabbed.** A live test against a real indexer grabbed nothing, for three reasons. Most music posts name tracks `01-artist_name-track_title-GRP.flac`; Wondarr read that as one long title and found no track in a post that plainly had it. It now also reads such a name as a scene name: the track number, the release's artist and the release's group tag come off, and what is left is the title (a live or remix file is still not the studio song, and a trailing tag that is not the release's group stays part of the title, which usually keeps the track from matching; a field that says live or remix is never taken for a group tag). A post whose Par2 files end in `.PAR2` counted as not clean, so it lost its file list and was never trimmed; extensions are now read in any case (`.PAR2`, `.RAR`, `.R00`). And a release whose files cannot be listed before the grab (a RAR set, obfuscated names, a magnet) was rejected as "not audio" every time; it stays a candidate now, scored lower, and the song is found once the client has the file list or the post is unpacked. `search.max_container_size_mb` now applies only to a post that downloads whole: a clean post is trimmed to the wanted tracks, so its size no longer counts. Four things keep that from going wrong:
  - **A release whose files cannot be listed has to be the song's.** Its name must start with the song's artist, whole (a surname in common is not enough), and name the song's album or the song; a compilation, soundtrack or various-artists set is turned away. Otherwise a magnet or a RAR set for the wrong "Greatest Hits" would be downloaded whole.
  - **A release that turns out not to hold the song is not grabbed again.** When the unpacked post or the magnet's file list has no such song, the release is blocklisted for the song, what Wondarr added is removed from SABnzbd or qBittorrent (job, downloaded files, the stopped torrent), and the search run counts as fruitless for the song's backoff instead of as a success.
  - **A post that could not be trimmed is not downloaded whole when it is over the limit.** If SABnzbd could not be asked, lists nothing, lists other files or a post with an archive in it, and the post is larger than `search.max_container_size_mb`, the job is removed and the grab fails with "The post could not be trimmed and is larger than the 1500 MB limit." Under the limit it downloads whole as before.
  - **A live, remix, demo, instrumental or karaoke release is never a studio song's.** The release name's own version words (`Live.at.Wembley`, `The.Remixes`, `Unplugged`, a `-LIVE` field, a bootleg) count for every file in it, so studio "Everlong" does not match a track of a live album; a live song can. A scene file name with one more word that is a version word (`…_live`) is not the studio song either. A release named after the song or its album is not a version of it: "Live and Let Die", "Live Forever", "Live Through This", "Long Live" and "Stripped" are titles. Artists with a hyphen of their own (`A-ha`, `Run-D.M.C.`) are found through the song's own artist, and a `feat.` clause on the artist field is ignored. A post the client did not unpack (archives left, no audio) or a torrent with no file list is failed without blocklisting the release.

  No migration.
- **Two adds of different new songs by the same new artist at once no longer fail the second one.** Both adds looked the artist up before either saved, so both tried to create it and the second save was refused by the artist's unique MusicBrainz id: a single add answered 422, a bulk add or a pasted list lost that song's row, and a manual or bulk match in the Match queue returned an error. The add now reads the artist again, which the first request has saved by then, and saves once more, so both songs credit the one artist and nothing of the refused write is left behind. A second failure still fails the song as before.
- **A usenet job's folder no longer stays in SABnzbd's complete folder after the import.** Wondarr removes a finished job with `del_files=1`, but SABnzbd deletes the files of a failed job only, never a completed job's folder: the live check left `Norah.Jones-Come.Away.with.Me-CD-FLAC-2002-FADA` with its `.nfo` and `.jpg` behind, and a post downloaded whole left every unpacked track. Wondarr now deletes that folder itself right after the client has removed the job (and when the item fails because the song is not in the post, or is removed while the job has finished), with `import.clean_leftover_folders` on. It does so only for a job it added, only once no other queued song uses the job and the client has removed it, and only for a folder that is a direct child of the folder SABnzbd finishes the category in (read from SABnzbd's own status, so a relative `complete_dir` works): never that folder itself, anything deeper such as the Artist/Album folders of a SABnzbd sorter, a category folder that ends in `*`, a filesystem root, a link, or Wondarr's staging folder. A job SABnzbd refuses to remove is left in SABnzbd with its folder, and Wondarr does not retry. A folder that fails a check stays and the log names it. No migration.
- **The SABnzbd connection test passes on a stock install.** SABnzbd's default completed folder is the relative `Downloads/complete`; the test took it at face value and failed with "that folder does not exist here; add a remote path mapping". Wondarr now asks SABnzbd for the absolute folder it really uses (its status, then its settings), for the test and for the leftover-folder cleanup alike. When neither gives an absolute folder, the test says so and asks for one in SABnzbd's **Config → Folders**. No migration.

## [0.1.6] — 2026-10-14

A small follow-up to 0.1.5: one Match-queue fix and a test-suite fix. Update by pulling `:0.1` (or `:0.1.6`).

**Upgrading from 0.1.5:** nothing to do. No database migration and no setting changes.

### Fixed
- **Matching reference files by hand no longer fails when another add of the same recording wins the race.** Choosing a candidate, a MusicBrainz id or a Deezer id in the Match queue, or accepting the top candidates in bulk, returned an error (or lost the whole group of files) if the song was added a moment earlier by another request. The file is now linked to the song that was added first.

## [0.1.5] — 2026-10-14

The backlog release: a "Download completed" notification event and a few notification-window fixes the owner asked for, song searches that wait for a free download slot instead of giving up, better matching on compilation folders and of which recording a song means, verification that no longer refuses the right file in two cases, and .NET's October security fixes. Update by pulling `:0.1` (or `:0.1.5`).

**Upgrading from 0.1.4:**
- **No database migration.** The search history gains a new outcome, `NoFreeSlot`, stored as text. Going back to 0.1.4 is not supported while such a run exists; they age out with the rest of the search history after 30 days (Housekeeping).
- **Security:** the image is built on .NET 10.0.13, which fixes three denial-of-service advisories, one of them in a library email notifications use. Updating is recommended.
- **Notifications** you already have are not subscribed to the new **On download completed** event; tick it in a notification's events if you want it.
- **A song search now waits up to two hours** for a free download slot (`search.slot_wait_minutes`, default 120, was 30). A value you set yourself is kept.
- **New scheduled task:** Rescan Soulseek Shares, daily (`soulseek.share_rescan_interval_hours`). It does nothing while sharing is off.

### Security
- **.NET 10.0.13 (Microsoft's October 2026 security release).** `System.Security.Cryptography.Pkcs`, which MailKit brings in for email notifications, is pinned to 10.0.13 (CVE-2026-70162, CVE-2026-84008, denial of service), and the Microsoft packages move from 10.0.12 to 10.0.13. The image is built on the patched ASP.NET Core runtime (CVE-2026-70159, a SignalR denial of service).

### Added
- **Rescan Soulseek Shares,** a new scheduled task (every 24 h, `soulseek.share_rescan_interval_hours`, 1 to 168). It asks slskd to rescan its shared folders, so files that reach them without an import (a reference library, your own copies) are shared too; the rescan after an import already covered Wondarr's own files. It does nothing, and its last result says why, when sharing is off or slskd is not running.
- The Queue and History show what a torrent or usenet grab came in. Under the song's title a muted line gives the release, the file inside it and, when other songs rode along, "with N other songs" (long names are cut off with the whole text in a tooltip, and wrap under the title on a phone). A Grabbed event in History shows the same, and lists the other songs by name when the event recorded them. Soulseek and YouTube rows are unchanged. The queue API gains `bundledWithCount`; the troubleshooting page explains why a torrent with only some files selected can stall at 98 to 99 % and why Wondarr fails it after 30 minutes and tries the next candidate.
- **An "On download completed" notification event.** It is sent once per download, when the source reports the file complete and before Wondarr verifies and imports it (so a song whose import then fails gets this message and a failure). It carries the song, the release name, source, quality and size: a webhook gets `eventType` `DownloadCompleted` with `song` and `release` objects as a grab does, Discord an embed in the standard colour, Apprise a plain message, and an email "Wondarr: downloaded Artist – Title" with the same detail table. An email notification in digest mode batches it with imports, upgrades and failures, in a "Downloaded" group before "Imported". Notifications you already have are not subscribed to it; tick it in the notification's events. No migration.

### Changed
- **A song search waits two hours for a free download slot** (`search.slot_wait_minutes`, was 30). It shows "Waiting for a free download slot", does not hold up other commands, and when a slot frees it checks the song again: a song that has met its cutoff meanwhile is not grabbed. If no slot frees in time the command ends *Completed* with "No free download slot after 2 h; the song stays wanted for the next Missing Search", instead of "Cancelled". **Cancel** in Tasks → Recent commands (or `DELETE /api/v1/command/{id}`) now also stops a search that is waiting for a slot; other running commands still cannot be cancelled. The search run is recorded with a new outcome, `NoFreeSlot` (a plain string in the database, so no migration), which the re-search backoff ignores; the Missing and Upgrade searches use it too when a slot is taken during a song's search.
- **A changed task interval** (`search.missing_interval_hours`, `search.upgrade_interval_hours`, `backup.interval_days`, `soulseek.share_rescan_interval_hours`) takes effect when `config.yml` is reloaded (on the next save of any Settings page), not only at start-up. The next run is the last run plus the new interval, or now if that is already past.
- **Closing the Add or Edit notification window with unsaved changes asks first** ("Discard unsaved changes?", with "Keep editing" and "Discard"), whether you use the X, Escape, a click outside or Cancel. It does not ask when nothing changed or after a save, and it cannot be closed while a save is on its way, so the result is always shown.
- **A stored optional secret can be cleared.** Next to an optional secret that holds a value (an email password, a webhook password) the notification form shows **Clear**; the field then reads "Will be cleared on save", with an Undo. The save request lists the field in the new `clearSecrets` array (`"clearSecrets": ["password"]`). A blank, `null`, omitted or masked secret keeps the stored one (under the same address rule), so existing API clients behave as before; only `clearSecrets` removes one. A name that is not a setting of the type is refused with a `400` on `clearSecrets`, a name that is not a secret or is required with a `400` on that field, and so is clearing a secret and sending a new value for it in one request. The notification schema now also carries `targetDefault` for the fields that have one.

### Fixed
- **The OpenAPI document types enums as the strings the API sends.** `QueueItemState`, `SearchOutcome`, `HistoryEventType`, `CommandStatus`, `CommandResult`, `CommandTrigger`, `ImportListItemState`, `ReferenceFileState`, `LibraryLayout`, `AlbumPolicy`, `AlbumContextKind` and `AuthenticationMethod` were listed as integers in `docs/api/openapi.json`, so a client generated from it got the wrong types. Each is now a string enum of the camelCase names (`"remotelyQueued"`); the JSON the API sends is unchanged. The Authentication row of System → Status now reads "Forms", "None" or "External" instead of the raw lowercase name.
- The interactive search header no longer says "The search was cancelled: Interactive search: N acceptable" for a search that finished normally; it reads "N acceptable of M results".
- The import log line prints just the quality ("FLAC 24-bit"), no longer with the upgrade flag glued on ("FLAC 24-bitFalse").
- The Media tools health check reads the fpcalc version from the "version" token ("1.5.1"), not the last word of the line ("SwR6.1.100)").
- Two adds of the same recording at once no longer fail the loser: when another request saved the song between the check and the write, the add now answers as it does for any song the library already holds (409 with the existing song's id for a single add, "already in the library" in a bulk add or a pasted list), and nothing of the losing write is left behind.
- A song-search lookup while MusicBrainz or Deezer is refusing the request (not just busy) answers with a 502 problem naming the provider, not a 503 "try again in a minute".
- Deleting a song that is queued, downloading, completed or importing is refused with a 409 and the song stays; before, the delete went through and removed its queue item mid-transfer. The song page's Delete dialog shows the API's message.
- **Verification no longer rejects the right file in two cases.** An AcoustID recording titled with a chapter-style subtitle ("MALAMENTE (Cap.1: Augurio)") now counts as the song "Malamente": one trailing bracketed or ` - ` suffix is dropped only when it starts with a chapter word (cap, capítulo, chapter, chap, act, acto) and digits or a roman numeral (not "Act I Love You" or "Cap Civil") and holds no version-ish word (version, take, mix, reprise, interlude, vivo, live, acoustic, demo and the like). Any other suffix ("(Taylor's Version)", "(En Vivo)", "(Pt. 2)") still rejects, and so do a different title or artist. A same-titled MusicBrainz duplicate is now held against the **file's** length rather than the song's, within the larger of the profile's tolerance and 10 s (the plain tolerance for a song with no stored length), so "Little Lion Man" (song 238 s, duplicate 247 s, file about 240 s) is no longer refused at the default 3 s tolerance; a duplicate 20 s away still is.
- **A torrent or usenet release titled only "[FLAC]" with 24-bit files** no longer finds none of its songs: unless its name explicitly claims 16-bit or CD ("16-bit", "16-44", "CD", "CDDA"), the container size window of a FLAC release reaches up to 24-bit/96 kHz (archive.org's *The Slip*), whatever 24-bit spelling the name uses ("24-96", "24-88.2", "Hi-Res", ...). A "16-bit" or "CD" release is still refused files that are not 16-bit sized, and when a wide-window release holds two copies of a song, the one that fits 16-bit wins.
- **Saving a Discord notification without retyping its webhook URL works.** The masked URL was being checked as if it were the address and refused; the stored value is now put back first and the result is what gets validated. A blank secret also now keeps the stored one, like the mask; to remove a secret, use **Clear** (`clearSecrets`).
- **A blank Email port and 587 are the same address.** Leaving the port empty and typing 587 no longer makes the form ask for the password again (the server already treated them as one).
- **Various Artists files no longer pass on a partial title.** A file on a compilation path ("Various Artists", "OST", a soundtrack folder) now needs the song's artist in its file name or as a whole folder name (an artist folder above a soundtrack album still counts), or a full title match: its own title equals the song's title (a remaster or explicit mark aside), not just part of it. A token of the artist's name in a folder ("Days" in "Days of Thunder OST") no longer counts as the artist, so "Story of a Girl" by Nine Days no longer picks up unrelated tracks from Various Artists folders. A full title match on such a path still passes, but scores below the same file in the artist's own folder.
- **Add songs lists the original recording first.** Where MusicBrainz has several recordings of the same artist and title, the one on an Official Album (not a compilation, soundtrack or, unless you asked for it, live album) that no other recording's album precedes now ranks first (singles and promos before the album do not hide it, a later re-recording is not the original, and a recording whose length is off the reference is never taken as the original), then the higher score, the earlier date and the length that most of them share; same-titled recordings stay together in the list. A plain "Artist - Title" add resolves to it too, so the song's length is the album track's and not a compilation's. When the ISRC bridge returns several such recordings, the release lists of the five with the earliest first-release dates are read to tell them apart, and if that fails the lookup carries on without them.
- **A song Deezer does not know takes its length from iTunes.** Without a Deezer hit the lookup had no length to check MusicBrainz against and could settle on a shortened edit ("Robyn - Dancing On My Own" at 218 s instead of 287 s). It now asks iTunes (singles and EPs passed over for the album, the longest length within 25 % of the MusicBrainz median, else the nearest) and searches MusicBrainz around that length. A Deezer length is never overridden, a length no MusicBrainz recording agrees with is ignored, and iTunes being unavailable changes nothing.

## [0.1.4] — 2026-10-14

Email notifications, and a correction to 0.1.3's Singles change. Update by pulling `:0.1` (or `:0.1.4`).

**Upgrading from 0.1.3:**
- **One database migration** (a table for pending email digests). A backup is written to `/config/backups/scheduled/` first, as for every migration.
- **Email** is a new type under Settings → Notifications; nothing changes until you add one.
- **Singles:** 0.1.3 gave a new single in an artist's Singles folder its own DATE tag, which could split the Singles album in Plex. 0.1.4 restores the shared date (each single's own date stays in ORIGINALDATE, which Plex shows). A single imported under 0.1.3 keeps its own DATE until its file is next re-tagged.

### Added
- **Email notifications.** A new **Email** notification type sends over SMTP (STARTTLS, SSL on connect or none; the password is kept secret like the other types') when Wondarr grabs, imports, upgrades or fails, and for health and update messages. Each email is HTML with a plain-text alternative and shows the artist, title, album, source, quality and size, a link to the song when you set the Wondarr address, and the album cover embedded from the album folder's `cover.jpg` (up to 500 KB). **Delivery** is either one email per song, or a digest: one email per window (5 to 1440 minutes, 30 by default) that lists what was imported, upgraded and failed. Only imports, upgrades and failures are batched; grabs, health and update messages are always sent at once. Pending digest entries are stored in the database, so a restart loses nothing; a failed send is retried with a backoff and logged as an error after the third failure in a row. **Upgrading:** an additive migration adds the `notification_digest_entry` table. The new dependency is MailKit (MIT).

### Fixed
- A new single filed into an artist's Singles folder takes the folder's shared date again (0.1.3 gave it its own date, which could split the Singles album in Plex); its real date stays in ORIGINALDATE.

## [0.1.3] — 2026-10-13

The last round of fixes from the 0.1.0 code review: searches stop at the cutoff and back off properly, commands can no longer be stranded, metadata services are paced with a margin and their failures stay contained, live updates survive a restart, the UI works at phone width, album folders carry the year, and the source ranking follows the design. Update by pulling `:0.1` (or `:0.1.3`).

**Upgrading from 0.1.2:**
- **No database migration.** Nothing is moved or rewritten on disk by the update itself.
- **Album folders now carry the year** (`Album (1994)`) in every layout preset; the Singles folder never does. New imports use the new folders straight away. Existing files move only when you run **Compact**: it now also moves files that are not where the template puts them, at most 250 per run in whole albums (run it again for the rest). Every moved file is re-tagged and re-filed, and Plex sees it as moved — Plex does not document whether a moved music file keeps its play count, rating and playlist entries, so take a backup first and run it at a quiet time. Until you do, an album that gets a new track has its files in two folders.
- **"Search now" stops at the cutoff,** like every automatic search: a song whose file already meets its profile's cutoff is not upgraded past it. Interactive search still lets you grab anything.
- **Ranking:** at equal quality Soulseek now outranks YouTube, which outranks torrents and usenet, and YouTube prefers official audio over music videos and user uploads. A `min_score` you set may now reject some YouTube videos and low-seeded torrents it used to accept.

### Changed
- **Album folders always carry the release year.** The Plexamp layout now files songs under `{Album Title} ({Release Year})`, so two albums with one title (Weezer's two self-titled records) no longer share a folder; with no known year the folder is just the title. A library whose naming template is still the old Plexamp preset, character for character, is treated as the preset and follows the new one (to keep the old layout, edit the template: any change makes it your own). A custom template is kept as written. New imports use the new folders at once; files already in the library stay where they are until you run **Compact library**, which now also moves a song whose file is not where the library's naming template puts it (same album, new folder; a file already at its rendered path, or at its `(2)` to `(99)` collision name, is left alone, and reference files are never moved). Until you do, a song added to an album that already has files in the old year-less folder is filed in the new folder. The Compact dialog counts those moves separately ("songs move to match the folder template") and warns first: each of those files is re-tagged and re-filed, and Plex sees them as moved, so take a backup and run it at a quiet time. One run makes at most 250 of them, whole albums at a time (an album's files are never split across two runs), and the dialog says "N of M template moves this run; run Compact again for the rest"; it lists the first 200 moves and says how many more there are. The Singles pseudo-album never carries a year (it holds an artist's singles from many years), so its folder stays plain `Singles` in every layout, and its songs' own dates are no longer overwritten by a sibling's. Only managed files inside the library root are considered, a case, accent or Unicode-form difference in a name is not a move, and a file whose move already failed for good to the same path is left alone until the template (and so the target) changes. The `%aunique` and ASCII-folding promises are gone from the docs: neither ever existed as a setting.
- **The source ranking follows the design.** A candidate's source preference now comes from its own source (Soulseek 100, YouTube 60, torrents and usenet 30; it was 100 for every source), and YouTube Music results are adjusted by type: Art Track +40, official video -20, user upload -40 (an official-source upload gets nothing). The adjustments together are still capped at ±50. At equal quality a Soulseek file now outranks a YouTube one, which outranks a torrent, and a profile's minimum score judges them by their own totals.
- **An automatic grab stops at the cutoff.** A song whose file already meets its quality profile's cutoff is never replaced by a scheduled search, an import list's search, a pushed release or the **Search** button, even when a better release exists; **Search** on such a song says "Already at the cutoff" and searches nothing. The interactive search still lists every release and lets you grab any of them. This follows Lidarr; it changes what **Search** did on a file at MP3-320 under the Standard profile, which used to fetch a FLAC.
- **Releases pushed from autobrr no longer delay a song's own searches.** A rejected push used to count as a fruitless search and could push the song's next Missing Search out by up to a week.
- **A little more room at the metadata rate limits.** MusicBrainz requests are spaced 1.05 s apart (was 1.0 s) and AcoustID requests 350 ms (was 333 ms), so network jitter cannot put two arrivals inside one server-side second.

### Fixed
- **The header's Health badge updates live, and live updates survive a restart.** The badge read the SignalR push in the wrong shape and never changed until a reload; it (and the Match badge) now also refresh every minute. The event stream retries forever with a capped back-off (and retries a failed first connect), refreshes every query when it reconnects, and shows "Live updates disconnected — reconnecting…" in the header while it is down.
- **The UI works at phone width.** The navbar can be opened and closed from a burger button in the header and closes when you follow a link, and wide tables scroll inside their own container instead of the whole page.
- **Lists refresh after a move or conversion has run,** not when it is only queued, and a failed plain Remove on the Queue page now shows its error above the table.
- **Dialogs start clean.** Song A's delete, move, convert or change-album error no longer shows when the dialog opens for song B.
- **Paged tables past the end.** After deleting everything on the last page, the table goes back to the last page that has rows instead of showing "nothing matches" with no pager.
- **The Soulseek search ladder and banned words are described as they are.** Wondarr cannot rewrite words the Soulseek server bans from searches: slskd (0.26.0) keeps the server's excluded-phrases list in a private field of `src/slskd/Application.cs` and exposes it in no API (`src/slskd/Core/API/Controllers/ServerController.cs` offers connect, disconnect and connection state only; read 2026-10-13, and the recorded `GET /api/v0/application` and `/server` responses in `tests/fixtures/slskd/live/` carry no such list). The docs no longer promise the wildcarding, and list the four queries Wondarr actually sends.
- **A song that is never found settles at the weekly search.** The Missing Search backoff only looked at the last 168 hours, which dropped the older failures, so a hopeless song was searched every day or three instead of weekly. It now counts the failures back to the last grab, and a song with no success on record whose oldest kept failure is three weeks old stays weekly although old runs are pruned.
- **A failed status write no longer stops a scheduled task until a restart.** If the database was busy when the executor marked a command started or finished, the command stayed Queued or Started and every later run of it was merged into that row. The write is tried three times, a command it still cannot mark is failed, and a row the executor no longer holds is failed as "Stranded" at the next enqueue.
- **Adding an album or a list searches the new songs even while a Missing Search is running.** The search that adding queues now names the songs it was queued for, so it is no longer merged into a Missing Search that chose its batch before they existed. A large add searches up to `search.missing_batch_size` songs at once and the rest at the next scheduled run; adds made while such a search is still waiting to start are folded into it, and a song that two searches would both work on is searched by one.
- **One slow YouTube download no longer holds up other automatic grabs,** and is no longer failed as "Peer did not respond" while it is still writing: the process-wide slot gate is let go of as soon as the queue item has taken the slot, and a YouTube grab without a handle is given 75 minutes, more than the longest `youtube.ytdlp.timeout_seconds` (other sources keep the 10-minute start timeout). A grab that was still in progress when Wondarr stopped is failed at the next start ("Wondarr restarted during the grab") so the song can be searched again.
- **YouTube searches honour 429 and 503.** Wondarr reads `Retry-After` (60 s when it is absent, at most an hour), pauses every YouTube search until then, skips the rest of the song's queries, and shows "YouTube is rate limiting Wondarr" instead of "no results".
- **A search waiting for a download slot no longer keeps "Search now" waiting.** Missing Search and Upgrade Search hand their place in the task queue back while they wait for a slot, as Search now already did, and a reference scan does the same while it waits for another scan of the same library.
- **`missingsearch` and `MissingSearch` are the same task,** so the second is no longer started beside the first. A cancel and the executor starting the same command can no longer both win, a command that finished a moment ago is never failed as stranded, and a command a schedule queued just before the executor started is no longer marked orphaned.
- **The next run shown on Tasks is the scheduler's,** including after **Run now**.
- **A `Retry-After` now holds back the requests already waiting.** Requests queued behind the one that was throttled used to go out inside the cooldown; each now takes a new slot after it, still one spacing apart.
- **A long `Retry-After` no longer ends in a timeout.** MusicBrainz, Cover Art Archive, Deezer, iTunes and AcoustID used the default 100 s client timeout around the whole wait, so a 3-minute cooldown failed every background lookup. The cooldown is now waited out in full, and only the network attempt itself is timed (30 s for MusicBrainz, Cover Art Archive, Deezer and iTunes; 20 s for AcoustID; headers and body together, so a stalled body is bounded too). A `Retry-After` beyond 300 s is clamped instead of obeyed for hours. A lookup that times out is one failed line in a pasted or synced list, not the end of the run.
- **A cover host that cannot be reached no longer fails an add.** An unreachable, timing-out or garbled Cover Art Archive, Deezer or iTunes now means no cover, with a warning in the log, for songs, albums and lists alike.
- **A provider's error page is no longer cached.** MusicBrainz, Deezer and iTunes answers are parsed before they are stored; a captive portal's HTML answered with 200 is a provider failure (and a debug log line with its first characters), not 30 days of failed lookups. An error page cached by an earlier version is fetched again and replaced.
- **The metadata cache is cleaned up.** The daily Housekeeping removes expired cached answers in batches and reports how many, so `wondarr.db` and its backups stop growing with every lookup.
- **A bulk add breaks ties toward the dated recording.** A pasted line or an ISRC whose candidates score the same now picks the album recording over an undated standalone snippet, as the Add songs list already did.

## [0.1.2] — 2026-10-13

The second round of fixes from the 0.1.0 code review: the no-login rule for local addresses only admits real local callers, stored secrets go only to the host they were saved for, files holding secrets are owner-only, torrents Wondarr did not add are never changed or removed, Gazelle freeleech tokens are spent only on grabs, and import lists never act on an empty or cut-short read. Update by pulling `:0.1` (or `:0.1.2`).

**Upgrading from 0.1.1:**
- **Everyone signs in once.** Sessions from before the update carry no credential stamp, so every browser is asked to sign in again.
- **The no-login rule checks the address you use.** With `auth_required: disabledForLocalAddresses`, a request skips the login only when it comes from a local address, carries no proxy header, **and** its host name is a local IP, `localhost`, a single-word name (`mediaserver`), or a `.local`, `.lan`, `.home.arpa` or `.internal` name. If you reach Wondarr by a full domain name on your LAN (for example `wondarr.example.com:1077`), you now get the sign-in page there; to keep skipping it, add the name to `server.allowed_hosts` in `config.yml` (an exact name, or `*.example.com`).
- **One database migration** (import-list items become unique per list; existing duplicates are merged). A backup is written to `/config/backups/scheduled/` first, as in 0.1.1.
- **Owner-only files.** On the first start, `config.yml`, the database, `slskd.yml` and every backup zip are made readable by Wondarr's user only (mode 600), whatever `UMASK` says.
- **API:** `DELETE /api/v1/referencelibrary/{id}` now requires `?songs=search|wanted|unmonitor`.

### Security
- **A stored secret is sent only to the address it was saved for.** A test or an update that names another host while leaving the secret masked used to send the stored indexer key, download client password, notification credential, slskd API key or Plex token to that host. Now the request must carry the secret itself and is refused with `400` ("Enter the API key again: the address changed.") on that field; the settings forms mark the field as required once you change the address. A different path or URL base on the same host still reuses the secret. For Plex, the stored token goes only to an address plex.tv lists for your account; any other address, even the selected one, needs a Plex token typed in each time.
- **Download links are kept only while they are needed.** A torrent, NZB or magnet link can carry a passkey or an indexer API key, and was stored in the candidate row for 30 days and in every backup. A container candidate now keeps its link only while it can still be grabbed: an accepted candidate of an automatic search, or any result of an interactive search, for at most 24 hours. The link is removed once the candidate is grabbed, fails or is rejected by an automatic search, and the daily Housekeeping task clears every link older than a day (so a stored link is gone within about 48 hours), including those already stored. A grab is refused after 24 hours, and grabbing a candidate whose link was cleared answers `410 Gone` and says to search again. Releases pushed from autobrr follow the same rule.
- **Settings of an indexer type, download client, notification or import list that is no longer available are masked** by key name (`key`, `token`, `password`, `secret`, `passkey`, `cookie`, `auth`) instead of coming back raw.
- **Every file that holds a secret is owner-only (`0600`) on Linux, whatever `UMASK` is:** `config.yml` (the first-run file is now written atomically), backups and the files a restore stages, `slskd.yml` and the database with its `-wal` and `-shm`. Files from earlier versions are tightened at the first start, which logs how many it changed, and stale `slskd.yml.*.tmp` files are deleted.
- **Log redaction covers a secret that contains `"` or `\`** in the JSON log.
- **The init script re-owns files under `/config` with `chown -h`,** so a symlink there can no longer make root change the owner of whatever it points at.
- **The "no login for local addresses" default is harder to abuse.** Under `auth_required: disabledForLocalAddresses` a request skips the login only if it carries none of the proxy headers (`X-Forwarded-For`, `Forwarded`, `X-Real-IP`, `X-Forwarded-Host`, `X-Forwarded-Proto`, `Via`, `X-Original-For`, `X-Original-Proto`, `X-Original-Host`, `X-Forwarded-Prefix`, `CF-Connecting-IP`, `True-Client-IP`), comes from a private address, and names a local-looking `Host` (an IP address, `localhost`, a name with no dot, or one ending in `.local`, `.lan`, `.home.arpa` or `.internal`). A reverse proxy that sends only `X-Real-IP` or `Forwarded` no longer hands the API key to the internet, and a web page that rebinds its own name to your LAN address can no longer read `/initialize.json`. First-login setup uses the same rule. A request that fails it simply needs a login. New `server.allowed_hosts` in `config.yml` lists extra names (exact, or `*.suffix`) that count as local.
- **Changing the username or password signs every other browser out.** The session cookie now carries a stamp of the stored credentials; the browser that made the change stays signed in. Cookies issued by an earlier version end once, so everyone signs in again after this update.
- **Sign-in is throttled.** `POST /login` and `POST /login/setup` allow 10 attempts a minute per address and run at most two password checks at once; past either limit the answer is `429` with `Retry-After`, and the login page says "Too many sign-in attempts. Wait a minute and try again."
- **Backups and log files download without the API key in the address.** The UI fetches a token that is good for one path and 60 seconds (`POST /api/v1/system/download-token`) and links with `?token=`. `?apikey=` still works for scripts.
- **The web UI cannot be framed by other sites.** HTML responses carry `Content-Security-Policy: frame-ancestors 'self'` (and `X-Frame-Options: SAMEORIGIN`). Add the origin of a dashboard that embeds Wondarr to the new `server.frame_ancestors` list.

### Changed
- **An item that returns to an import list gets its song back.** When an item that left the source comes back, a song that Mirror deleted is added again and a song that the list's policy unmonitored is monitored again; a song you unmonitored yourself stays as it is.
- **Songs an import list adds wait for the first reference scan before they are searched.** While a reference library has files it has not identified, list-added songs are added without a search, Health says so, and the hourly list sync starts a search for each when the scan is done, or after 24 hours at the latest (Health then warns). Nothing is searched from there while search-on-add is off. Songs you add by hand or from a pasted list are searched at once.
- **Free text in a bulk add or a pasted list is added only when it closely matches.** A line with no artist (`Hallelujah`) goes to the Unresolved page; a line such as `Jeff Buckley Hallelujah` is added only when the best match's artist and title are close to what was typed (a typo is fine, another artist is not). Searching by free text on the Add Songs page now also prefers the hit that matches what was typed over the first hit Deezer returned.
- **The scheduled missing-song search leaves import-list songs alone while a reference scan is pending** (for up to 24 hours), so the wait for the scan is not undone by the next scheduled search. A Deezer playlist that returns a few tracks fewer than Deezer announces (unavailable tracks) is read as whole; one that returns far fewer is a short read that skips removals until you trust the next read.
- **A list whose read looked wrong can be released with "Trust the next read".** A button in Settings → Import lists (and `POST /api/v1/importlist/{id}/trustnextread`) makes the next read believed whatever its size; editing the source only switches off the "under half" check for the next read.
- **A shared folder, a downloads folder or a library root can no longer be `/`, `/config` or inside it.** Sharing `/config` would have published the API key on Soulseek. A value you save is refused with `400`; a configuration that already has one keeps loading, Health shows an error naming the setting, and the shared folder is left out of what slskd is told to share. A shared folder that contains `/config` (such as `/data` when the data directory is `/data/config`) is refused too.
- **Cancelling a torrent download removes the torrent only if Wondarr added it** (in that grab or a bundled song's), no other song uses it, every file is at 0 %, and qBittorrent is not checking, moving, fetching metadata or reporting an error. Otherwise it only switches that song's file off, and a torrent Wondarr did not add is left exactly as it is.
- **A Prowlarr indexer has a "Minimum seeders" setting** (default 1, as for Torznab) and skips torrents with fewer seeders. Usenet results are not filtered.

- **A missing reference file makes its song wanted again, but only after a grace period.** The song keeps the file until a later scan finds it still gone and it has been missing for at least 24 hours. A scan that finds more than 10 % of a library's owned files (or more than 200; never fewer than 3 files) missing at once treats it as an unmounted share: nothing is released and Health warns. A renamed or moved file is followed by its song. A changed file no longer resets a Skipped or Adopted row.
- **Deleting a reference library asks what happens to the songs it owned:** keep them wanted (the default), search every wanted song now, or unmonitor them. `DELETE /api/v1/referencelibrary/{id}` now requires `songs=search|wanted|unmonitor`, and `GET /api/v1/referencelibrary/{id}/ownedsongs` returns the count.

### Fixed
- **One song an import list or pasted list cannot add no longer stops the rest.** The item goes to the Unresolved page with the error as its reason, and is tried again when its text changes; every other item is added.
- **Changing a song's monitored state yourself stops an import list from changing it back.** Monitoring or unmonitoring a song (on its page, through the API or in the mass editor) now clears the list's "unmonitored by policy" mark at once, so a returning list item no longer monitors a song you unmonitored.
- **An import list no longer acts on a read that went wrong.** A YouTube Music layout change, a Deezer page shorter than 100 rows, or a list longer than a provider's limit (10 000 items) used to read as "these songs left the list", and Mirror deleted them or AddAndUnmonitor unmonitored them. Now a read that failed, stopped at a limit, came back empty or came back under half of the last complete read (for a list of 20 or more) adds new items and removes nothing; the list's status says why and Health warns until the next complete read.
- **Two syncs of one import list no longer run at once.** "Sync now" and the hourly sync could read the same list together, creating a second Plex playlist and duplicate items. Each list now has a gate (the manual sync waits, the hourly run skips the list), and a unique index on a list's items, added after a lossless clean-up of existing duplicates, backs it.
- **A YouTube 429 or 5xx is recorded as a failed read of the list,** with its next sync time, instead of being retried every hour.
- **Unresolved import-list items whose text changed at the source are looked up again.**
- **Mirror no longer deletes a song that an import or a grab has just reached.** It takes the song's file lock and checks again for a file, an unfinished download and a compaction move before it deletes, and unmonitors the song instead when it is busy.
- **One bad identity no longer fails a whole batch of songs.** A song with the same Deezer id or MusicBrainz id as a stored one is the same song, whichever id the identity carries, so a track that sits in two playlists no longer breaks the second playlist's sync. In a reference library, a chunk that fails is retried at the next scan and the rest of the run goes on.
- **Grabs and bundles respect reference files.** A song the user owns through a reference file is not grabbed after waiting for a download slot, and a bundle never includes it.
- **A reference file with a backslash in its name keeps it on Linux** (`AC\DC.mp3` is no longer looked up as `AC/DC.mp3`).
- **A torrent grab no longer switches off the other files of a torrent that is already in qBittorrent.** Gazelle releases carry no info-hash, so a grab for a second or third song of an album, or a grab of a release you already had, set every other file of the torrent to "do not download". Now only a torrent Wondarr has just added gets that treatment; in every other case the wanted files are only raised to priority 1, and a stopped torrent that still needs data is started again and the log says so.
- **Searching Gazelle no longer spends freeleech tokens.** The token flag was in every release's link, so reading the files of a release beyond the first five downloaded it with the flag. The flag is added only when a release is grabbed.
- **Gazelle's limit of 5 requests per 10 seconds counts retries.** The tracker has its own HTTP client with no retry handler; Wondarr retries a 502, 503, 504 or timeout twice itself, taking a turn of the limiter for every attempt, and a `429` keeps the tracker quiet for its `Retry-After`.
- **qBittorrent's "keep incomplete torrents in" folder works.** A file at 100 % is found in the incomplete folder while the torrent is incomplete, and waiting for qBittorrent to move it is a wait, not a failed download.
- **A usenet job trimmed for one song is not reused for another song whose file the trim removed.** A bundled song whose release id contains `&` or `+` finds its partner's job instead of adding a second copy of the post.
- **A magnet link whose first `xt` is `urn:btmh:` (a hybrid torrent) is accepted;** the `urn:btih:` hash is used.
- **A failed grab leaves nothing behind.** A torrent Wondarr had just added and could not set up is removed (it has no data yet); one you added is left as it was. A SABnzbd job that cannot be resumed is deleted, and so is the job of a failed download once no other song uses it. The qBittorrent session cache keeps one session per client instead of growing with every settings change.
- **The login cookie is `Secure` behind a TLS-terminating proxy.** It is marked `Secure` when the request is HTTPS or the first `X-Forwarded-Proto` value is `https`.
- **No "Overriding HTTP_PORTS '8080'" warning at every start.** The image clears the .NET base image's `ASPNETCORE_HTTP_PORTS`; Wondarr binds the port from `server.port` and never used it.

## [0.1.1] — 2026-10-11

Fixes from a full code review of 0.1.0: files that move are always recorded, compaction can no longer get stuck, a slow slskd or indexer no longer stops the app or a search batch, and the release workflow publishes an image only after its tests and smoke checks pass. Update by pulling `:0.1` (or `:0.1.1`).

**Upgrading from 0.1.0:** the first start applies one database migration and, before it, writes a backup to `/config/backups/scheduled/` (named `wondarr_pre-unknown_…zip` this once, since 0.1.0 did not record its version). Leave about twice the database's size free in `/config`; if the backup cannot be written, Wondarr stops before changing anything and says why in the log.

### Added
- **An automatic backup before an upgrade migrates your database.** When a new version has database changes to apply, Wondarr first writes a backup (`wondarr_pre-<previous version>_<time>.zip`, in the scheduled backups, cleared out by the usual retention). If that backup fails, nothing is migrated and Wondarr does not start, so a failed upgrade can always be rolled back.
- **Restores keep the last three sets of replaced files** (`*.pre-restore`, `.pre-restore.1`, `.pre-restore.2`), and a restore that is interrupted part-way is finished at the next start instead of leaving a fresh `config.yml` with a new API key. How to undo a restore is in the deployment guide.
- **`backup.max_restore_database_bytes`** (default 4 GiB): the most a restore will extract from an uploaded backup's database.

### Changed
- **Choosing a song's album now moves its file.** In Change album, a managed file is moved to the folder the naming template renders for the new album and retagged, with its lyrics and cover, and Plex is asked to scan the old and new folders. The dialog says "The file will be moved to the new album's folder" and follows the move until it finishes. `PUT /api/v1/song/{id}/albumcontext` returns the new `refileCommandId` (nothing is queued for a song with no file or only a reference file, which are never touched). While a Compact run has the song the choice is refused with a 409.
- **Compact empties Plex's trash only when that is safe.** It leaves the trash alone, logs why and says so in the run's result when the scan was not seen to finish, when Plex's own "empty trash automatically" (`autoEmptyTrash`) is on, or when a folder of the Plex section cannot be confirmed present (missing, empty like an unmounted share, or not under any library or reference library root). Before, it emptied after a 10 minute timeout whatever Plex was doing.
- **Housekeeping's `VACUUM` waits for a quiet moment.** It is skipped, and logged as "imports in progress", while a download is waiting to be imported or an import is running. The app's SQLite connections now wait up to 60 seconds for a lock.
- **Releases publish a tested image.** The image is pushed under a `sha-*` tag only; `:<version>`, `:<major>.<minor>`, `:latest` and `:develop` move after the tests and the amd64 and arm64 smoke runs pass, and `:latest` follows only the highest stable release. The ffmpeg image is pinned by digest and every GitHub Action by commit.
- **Switching between the bundled slskd and your own takes effect at once.** Saving **Settings → Soulseek → Connection** with a different mode stops the bundled slskd (or starts it) without restarting Wondarr, and the API no longer answers `restartsWondarr`.
- **Stopping Wondarr fits in Docker's default 10 seconds.** The container's process manager and the .NET host are given a budget that adds up to less than 10 s (`S6_SERVICES_GRACETIME` 8.5 s, `S6_KILL_GRACETIME` 1 s, host shutdown 8 s), and slskd is asked to stop (SIGTERM, up to 4 s) before it is killed, so it can log out and save its transfers.

### Fixed
- **A file that moved is always recorded.** A recycle whose time stamp is refused (library files owned by another user, or a mount that refuses it) no longer fails after the old file is already in the bin; the placer also says so, instead of "untouched", when a recycle fails after the move. An import, library move or conversion whose placement moved the file and then failed (a refused chmod, a download that could not be removed) is now recorded as placed instead of leaving the song pointing at nothing, every database write after a move ignores a shutdown, and a restart finds the file an interrupted import had already placed instead of grabbing a second copy beside it. An upgrade that renames the file takes its `.lrc` sidecar along, and conversions and library moves decide from the song as it is when they get their turn.
- **The recycle bin cannot delete another library's files.** A library cannot be created or moved onto, around or inside the recycle bin, and the bin's cleanup skips any library or reference root it finds under it (and does nothing at all when the bin sits inside one). Health reports an error when `import.recycle_bin_path` overlaps a library or reference root.
- **A transcoded YouTube download is no longer lost when AcoustID is down.** The queue item now points at the transcoded file, so a deferred import finds it again and a rejection deletes it.
- **A failed import no longer re-files the song.** The album alignment made before tagging is dropped when tagging or placement fails.
- **A slow media tool no longer blocklists a good file.** An ffprobe, decode-check or fpcalc timeout defers the import.
- **Formats Wondarr cannot tag are turned away early.** APE, WavPack and WMA are rejected (`untaggableFormat`) instead of being grabbed again and again, unless a conversion rule in the library turns them into a format it can tag.
- **A rejected AcoustID key is reported.** Health shows an error naming AcoustID and where to fix the key, and imports waiting on it fail after about an hour and a half with a message that names the key, without blocklisting the file.
- **ffmpeg never waits on a terminal.** The transcode, decode check and fingerprint cut pass `-nostdin`, and the transcode passes `-n`.
- **A compaction that fails can no longer block its library, and one that is cut short is finished.** A move that keeps failing is retried three times and then given up on: its file goes back where it came from (or stays, named in the log and the result) and the song points at it. A move whose song was deleted sends its staged file to the recycle bin. A song with a move in flight cannot be deleted (409). After a restart, Wondarr queues Compact for every library with unfinished moves, and a **Compaction** health warning names the library until they are done. Database writes after a file has moved are no longer cancelled by a shutdown, a file an interrupted run had already placed is found and recorded, and a placement that reports an error after putting the file down is recorded as placed.
- **Choosing an album during a compaction is no longer overwritten.** The choice is refused until the run finishes, and a run never applies its plan over an album you pinned after it was made.
- **"Adopt now" beside a scan no longer copies every file twice.** It takes the same per-library gate as the scan, and adoption holds each song's file lock while it files the copy.
- **A backup from a newer Wondarr is refused** at restore time, naming the newest unknown migration, and Health shows an error when the live database was written by a newer Wondarr.
- **Two backups at once can no longer tear each other.** Backups and restore staging are serialised, temporary files are uniquely named, an existing backup is never overwritten, and leftover temporary files older than an hour are deleted at start.
- **A restore sets the database aside complete.** The write-ahead log is folded into the database first, so renaming `wondarr.db.pre-restore` back loses nothing.
- **A slow slskd no longer stops Wondarr.** In external mode one poll that took more than 5 seconds ended the whole app, which then crash-looped; it is now reported as "slskd did not answer within 5 s". In bundled mode a slow poll silently ended the supervisor, and after the first minute one failed poll killed a healthy slskd; now a restart needs 3 failed polls in a row ("slskd not answering (n/3)").
- **A search provider that times out fails one query, not the whole batch.** Soulseek, YouTube Music, Torznab, Newznab, Gazelle and Prowlarr timeouts are failed queries; a Missing or Upgrade search carries on with the next song, a timeout during a grab is a failed grab rather than a cancelled run, and a slow Prowlarr search is logged instead of coming back empty without a trace. yt-dlp exiting with code 101 is a failed download, not a cancellation.
- **A restart no longer resets the Soulseek search allowance.** The 30-per-4-minutes window is kept in `/config/slskd/search-budget.json` and reloaded at start.
- **A slskd left running by a crashed Wondarr is cleaned up.** Wondarr keeps slskd's pid in `/config/slskd/slskd.pid` and kills a leftover slskd (never any other process) before starting a new one.
- **A cancelled Soulseek search is stopped before it is deleted**, and its place in the search allowance is held until slskd says it is gone.
- **A process whose output pipe stays open after a kill can no longer hang a download** (the drain is capped at 5 seconds).

## [0.1.0] — 2026-10-10

The first public release: every phase of the plan (0–8) is in. Install: `docker pull ghcr.io/wulfftech/wondarr:0.1.0` (linux/amd64, linux/arm64); documentation at https://wulfftech.github.io/wondarr/.

### New since the release candidate (0.1.0-rc.1)

#### Added
- **Wondarr tells you when a newer version is out.** It never updates itself (it runs in a container), but twice a day it asks GitHub's public releases list for the newest release. An **Update available** badge appears in the header (dismiss it for that version), **System → Updates** shows the release notes and how to update with Docker Compose, `docker run` and Unraid, **System → Status** has an Update row, and a new **On update available** notification event is sent once per version. A release candidate hears about newer candidates and the release; a development build is never told it is out of date. Turn it off under **Settings → General → Updates** or with `update.check_enabled` / `APP__UPDATE__CHECK_ENABLED`; off, Wondarr makes no request at all. New API: `GET /api/v1/update`, `POST /api/v1/update/check`, `GET`/`PUT /api/v1/update/settings`; new task `CheckForUpdates` (every 12 hours).
- **A page for every song.** Click a song's title (in the Library, Wanted, Activity's Queue and History) to open its page: the cover and status at the top with Search, Interactive search (inline), Change album, Convert, Move and Delete; then tabs for the file (quality, codec, ReplayGain, AcoustID, where it came from), About (MusicBrainz, Deezer and every release it appears on), Last.fm (with a key), Lyrics, History, and its Queue and blocklist. The Library keeps its filters in the address, so Back returns to the same list, and the Change album dialog scrolls and gets a filter box when a song is on many releases.
- **A wider Change album dialog.** Each album shows its cover, its own artist (a compilation reads "by Various Artists" with a Compilation badge), the track number, and the release and first-release years.
- **The data behind a song page** in the API: the file in full (sample rate, bit depth, ReplayGain, AcoustID, where it came from), `GET /song/{id}/details` (the releases it appears on, MusicBrainz and Deezer facts including BPM), `GET /song/{id}/lyrics`, and `songId` filters on the queue and blocklist.
- **Optional Last.fm and AcoustID keys in Settings, and Last.fm facts on the song page's data.** Settings → General has a **Metadata services** card: the AcoustID client key and a new Last.fm API key (`lastfm.api_key`, `APP__LASTFM__API_KEY`), each stored without ever being shown again, each with a **Test** button and a link to where the key is made; a key set by an environment variable shows as read-only. With a Last.fm key, `GET /api/v1/song/{id}/details` gains `lastFm` (listeners, plays, top tags, a plain-text wiki, the artist's bio and up to ten similar tracks, with the Wondarr song when you already own it). Last.fm calls stay under four a second, are cached for 24 hours and back off when Last.fm rate limits; a Last.fm import list with no key of its own reads with the global one.
- **Create your login on the login page.** With `auth: forms` and no login yet, the login page asks for one (username, password twice) instead of a sign-in form that can never succeed; from the local network only, and it signs you in.

#### Changed
- **Song page and Change album polish.** A cover that fails to load shows the placeholder instead of an empty square, editions of one album are grouped into a single expandable row ("N editions") in Change album and Appears on, and Library stays highlighted in the sidebar on a song page.

#### Fixed
- **Songs added together no longer lose their search when the download slots are full.** Adding ten songs at once left most of them "Cancelled — No free download slot" and waiting for the next 6-hourly Missing Search. A search that found something now waits for a slot (up to `search.slot_wait_minutes`, 30 by default; Tasks shows "Waiting for a download slot") and grabs the best candidate it already found when one frees, without searching again. Waiting searches no longer hold up other tasks.
- **A file from an unrelated track is no longer grabbed.** A Soulseek result was accepted whatever its title, and a path with "Various Artists" or "OST" in it skipped the artist check entirely, so "Lonely Girl" on a jazz anthology was downloaded for "Story of a Girl". A candidate's own track title (from the file name, never the folders) now has to be close to the song's, or it is rejected with `Title mismatch`; a title that holds the other as a parenthesised part ("Absolutely (Story of a Girl)") still matches. On a compilation path the file name must name the artist or the song almost exactly, or the result is rejected with `Artist mismatch`.
- **A busy MusicBrainz no longer turns Add songs into a server error.** A `Retry-After` from any metadata host (429 or 503) now holds back every later request to that host. Background work (syncs, pasted lists) waits it out and keeps its three retries; a search someone is waiting on retries twice and fails fast when the host asks for more than 15 seconds. If it still does not answer, the Search and Album tabs show what Deezer found with a notice above the results, and `POST /song/lookup` and `GET /album/lookup` send the list as before with an `X-Wondarr-Partial: musicbrainz` header. Only when neither provider answers is it a 503 problem ("Song search is unavailable", with a `Retry-After`) whose detail the page shows; the song and album endpoints that read from MusicBrainz or Deezer answer a provider outage with the same 503 instead of a 500.
- **The Match queue writes songs as `Artist - Title`**, like everywhere else, and shows the top candidate's length difference in its own **Δ Length** column.
- **Pressing Add on one search result no longer spins every Add button**, and an error shows on the row that failed.
- **The Tasks page's Task column is only as wide as its longest name.**
- **A reference library scan no longer downloads songs you already own.** Songs found in a reference library were being searched for (and grabbed again) the moment they were added, because the search ran before their file was recorded. They are now added without a search, and a song a reference file identifies is skipped by the missing-song search and left out of Wanted. A song whose file goes missing is wanted again, as before.
- **Scanning a second reference library is no longer swallowed by the first scan.** Starting a scan while another library's scan was queued or running returned the other scan and never scanned the library you asked for. A queued command is now reused only when it is the same command with the same settings, so two libraries queue two scans.

### Since the first development builds
#### Added
- **Songs, not albums.** One MusicBrainz recording per song; add by search (with length, release types, cover and a Deezer preview), by album (all or some of its tracks, pinned to the release), or by pasting up to 1000 `Artist - Title` lines; unresolved lines wait in a review screen.
- **Soulseek first, through a bundled slskd** (or your own slskd): searches within Soulseek's limits (≤ 30 per 4 minutes, ≤ 2 at once), candidates scored on identity, quality and availability, a wrong file caught after download and the next candidate tried; Settings → Soulseek writes slskd's own configuration, including "Share my library".
- **YouTube Music second** (off by default): Art Tracks first, yt-dlp with Deno, bot-check backoff, transcoded to AAC 256 by default and ranked as its OPUS-160 source so a better copy still replaces it.
- **Torrents and usenet last**: Torznab, Newznab, Prowlarr and Gazelle indexers; qBittorrent (4.5+ and 5.x) downloads only the wanted files of an album torrent and keeps seeding; SABnzbd posts trimmed where possible; other wanted songs in the same release ride along on one grab; `release/push` for autobrr.
- **Verified imports**: ffprobe, duration and AcoustID fingerprint checks; Picard-compatible tags; a **spectral fake-lossless check** that refuses a FLAC made from a lossy file (its spectrum stops below 19.5 kHz).
- **Libraries**: flat, artist, artist/album and a **Plexamp** preset whose album policy files each song under the fewest albums per artist (sticky, with a Compact task); several libraries, each with its own Plex section; covers, `cover.jpg`, LRCLIB lyrics; conversion rules per source (keep, AAC, MP3, Opus, FLAC/ALAC from lossless only) and on demand; optional **ReplayGain** track tags.
- **Quality profiles and upgrades**: Lidarr-style profiles (defaults "Standard 320" and "Lossless"), cutoff, fingerprint-confirmed automatic upgrades, the old file to the recycle bin.
- **Inputs**: synced import lists — CSV/Exportify (any language), Deezer playlists and artist top tracks, YouTube Music playlists, Last.fm, ListenBrainz, and your existing music folder as a reference library (identified by tags, ISRC, AcoustID or text, with a Match queue for the rest; your files are never changed); playlists kept in Plex and as `.m3u8`.
- **Plex**: sign in with plex.tv, partial scans after imports, playlists updated in place.
- **The Library page**: filters, saved views, tags, and a mass editor (monitor, quality profile, library, tags, delete) over many songs at once.
- **Operations**: Activity (queue with live progress, history, blocklist), Wanted (missing, cutoff unmet), System → Tasks / Backup (scheduled and on demand, staged restore) / Logs, a daily Housekeeping task, notifications (Webhook, Discord, Apprise), Settings → General (API key, login account).
- **\*arr conventions**: `/api/v1` with `X-Api-Key`, Lidarr's queue/history/system shapes for Homepage, Unpackerr and autobrr, the API reference at `/docs`; Docker with `/config`, `/data`, `PUID/PGID/UMASK/TZ`; an Unraid template.

#### Upgrading from a development build
- A database from any earlier build, including the 0.0.1-alpha.1 image under its old name (`compilarr.db`), is migrated on the first start; take a backup first (System → Backup → Back up now).

#### Changed
- **Renamed from Compilarr to Wondarr** (2026-09-28): the image is `ghcr.io/wulfftech/wondarr`; an existing `/config/compilarr.db` is renamed to `wondarr.db` on first start; `COMPILARR_CONFIG_DIR` is still honoured.

## [0.0.1-alpha.1] — 2026-09-28

Phase 0 — skeleton, foundations and a runnable single-container image (`ghcr.io/wulfftech/compilarr:0.0.1-alpha.1`, amd64 + arm64).

### Added
- Solution skeleton: `Compilarr.sln`, `src/Compilarr.Core`, `src/Compilarr.Api`, test projects, `global.json` pinning the .NET 10 SDK, `Directory.Build.props` and `Directory.Packages.props`.
- Configuration from `/config/config.yml` with `APP__` environment-variable overrides, typed and validated options, and a generated API key on first run.
- SQLite persistence with EF Core, checked-in migrations and a startup migration step.
- Authentication ported from Lidarr: API key (`X-Api-Key`, `apikey`, Bearer), Forms login with "disabled for local addresses", and URL base support for reverse proxies.
- `/ping`, `/api/v1/system/status` (Lidarr field set) and `/api/v1/health` with database, folder and bundled-slskd checks.
- Structured logging with a redaction filter that keeps secrets (API keys, Soulseek password, Plex token) out of logs and log files.
- Persisted command queue with `/api/v1/command` (Lidarr-shaped) and Quartz-scheduled tasks whose last/next run survive restarts.
- SignalR hub for real-time UI events.
- React 19 + TypeScript + Vite frontend shell (routing, theme, API client, loading/empty/error states).
- Bundled slskd supervisor: downloads the pinned release, renders its configuration and runs it as a separate process.
- Docker image (amd64/arm64): multi-stage build with s6-overlay (`PUID`/`PGID`/`UMASK`/`TZ`), ffmpeg/ffprobe, Chromaprint `fpcalc`, Deno and slskd.
- CI workflow building and testing the backend and the frontend, including the ported-code attribution check.

### Security
- No secrets in the repository; `.env` is git-ignored and redaction is applied before log output.

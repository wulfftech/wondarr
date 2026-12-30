# Architecture Decision Records

One file per decision, numbered; superseded ADRs get a "Superseded by" line. 0011 was removed. New ADRs use `0000-template.md`.

| ADR | Title | Status |
|---|---|---|
| 0001 | The unit of work is a MusicBrainz recording, filed under an assigned album context | Accepted (amended 2026-12-25) |
| 0002 | Build new; port subsystems from Lidarr/Prowlarr (GPL-3.0) and logic from SoulSync/spotDL (MIT) | Accepted (amended 2026-12-25) |
| 0003 | Stack: C#/.NET 10, ASP.NET Core, EF Core + SQLite, React 19 + Vite; GPL-3.0 | Accepted (amended 2026-12-25) |
| 0004 | Soulseek via a bundled, app-supervised slskd process; never an embedded client library | Accepted (amended 2026-12-25) |
| 0005 | Source ladder Soulseek → YouTube Music → torrents/usenet behind one SourceProvider interface | Accepted (amended 2026-12-25, 2026-12-28, 2026-12-29) |
| 0006 | Every import is verified (ffprobe, duration, AcoustID) and failures auto-retry the next candidate | Accepted (amended 2026-12-25) |
| 0007 | Library layouts and the Plexamp preset keep an album layer with a sticky "fewest albums" policy | Accepted |
| 0008 | Quality model derived from Lidarr with Opus tiers; default cutoff 320; transcodes keep source quality | Accepted (amended 2026-10-07, 2026-12-25) |
| 0009 | Torrent/usenet v1 scope: qBittorrent selective single-file download and SABnzbd whole-post | Accepted (amended 2026-12-28) |
| 0010 | *arr-compatible API, Docker conventions, port 1077 | Accepted (amended 2026-12-25) |
| 0012 | Inputs: reference libraries with a match queue, Exportify CSV, playlist and scrobble lists | Accepted (amended 2026-12-25) |
| 0013 | Discover: song radio from ListenBrainz, Last.fm and Deezer, with previews | Accepted |
| 0014 | Music videos: opt-in, one per song, MKV from YouTube, folder or beside-the-track layout | Accepted |
| 0015 | Request page: Plex sign-in, songs, albums and artists, an owner queue, everything under `/request` | Accepted |
| 0016 | Sign in with a domain account, or through a proxy that names the person; both beside the stored login | Accepted |
| 0017 | Users with three access levels: Read, Manage, Admin; merge with a domain account | Accepted |

# Reference compose and config

```yaml
services:
  wondarr:
    image: ghcr.io/wulfftech/wondarr:latest   # slskd is bundled inside this image (§9.1)
    container_name: wondarr
    environment:
      - PUID=1000
      - PGID=1000
      - UMASK=002
      - TZ=Australia/Brisbane
      # everything else (Soulseek account, shares, sources, Plex, profiles) is set in the UI
    volumes:
      - ./config/wondarr:/config          # app DB/config/logs; bundled slskd state under /config/slskd
      - /data:/data                         # /data/downloads/{slskd,torrents,usenet}, /data/music
    ports:
      - "1077:1077"        # web UI / API
      - "50300:50300"      # Soulseek listen port for the bundled slskd (forward it for best results)
    healthcheck:
      test: ["CMD", "wget", "-q", "--spider", "http://localhost:1077/ping"]
      interval: 30s
    restart: unless-stopped

  # Optional companions (the app talks to them over their APIs):
  # qbittorrent: ...   sabnzbd: ...   prowlarr: ...   bgutil-provider: brainicism/bgutil-ytdlp-pot-provider

  # External-slskd mode instead of the bundled one: set APP__SOULSEEK__MODE=external,
  # APP__SOULSEEK__EXTERNAL__URL (the URL of your slskd, e.g. http://slskd:5030),
  # APP__SOULSEEK__EXTERNAL__API_KEY (your slskd's API key) and APP__SOULSEEK__DOWNLOADS_DIR
  # (the same folder your slskd downloads into, seen from this container), and run
  # slskd/slskd:latest with SLSKD_REMOTE_CONFIGURATION=true (§9.5, "External mode").
```

`/config/<app>/config.yml` (subset):

```yaml
server: { port: 1077, url_base: "", auth: forms, api_key: "<generated>" }
metadata:
  musicbrainz: { user_agent: "<app>/0.1 (you@example.com)", rate_limit_rps: 1 }
  acoustid: { client_key: "<register at acoustid.org>", min_score: 0.7, review_score: 0.5 }
  lyrics: { provider: lrclib, write_lrc: true, embed_unsynced: true }
deezer_preview: { enabled: true }          # env APP__DEEZER_PREVIEW__ENABLED; false never contacts Deezer's preview servers (§6.5)
soulseek:                                  # rendered into /config/slskd/slskd.yml (§9.5)
  mode: bundled                            # bundled | external
  username: <dedicated-soulseek-user>
  password: <password>
  listen_port: 50300
  share_library: true                      # "Share my library" toggle
  shared_folders: [/data/music]
  upload_slots: 10
  upload_speed_limit_kib: 2000
  # external:                              # only in external mode (§9.5, "External mode")
  #   url: http://slskd:5030
  #   api_key: <your slskd's API key>
  #   web_username: <slskd web login>      # only for slskd's YAML options API
  #   web_password: <slskd web password>
  #   rescan_shares: false                 # ask your slskd to rescan its shares after imports
sources:
  - type: slskd
    name: Soulseek
    # url/api_key only needed in external mode
    max_concurrent_downloads: 3
    search_timeout_ms: 8000
    preferred_formats: [flac, mp3, m4a]
    ignore_users: []
  - type: youtube
    name: YouTube Music
    prefer_topic_channel: true
    allow_videos: false
    # output policy (§7.4): fully configurable; also overridable per library and per grab
    output: { codec: aac, mode: cbr, bitrate_kbps: 256, container: m4a, sample_rate: keep }
    # e.g. { codec: mp3, mode: vbr, quality: 0 } or { codec: opus, keep: true }; ranked as OPUS-160 regardless
    cookies_file: null
    po_token_provider: null
    # yt-dlp itself (config.yml: youtube.ytdlp.*)
    ytdlp:
      auto_update: true        # Wondarr copies the bundled yt-dlp to <config>/tools/yt-dlp and keeps the copy current; env APP__YOUTUBE__YTDLP__AUTO_UPDATE
      update_channel: stable   # stable | nightly; env APP__YOUTUBE__YTDLP__UPDATE_CHANNEL
      # binary_path: yt-dlp    # any other value is your own binary: never copied, never updated
  - type: torznab
    name: Prowlarr
    url: http://prowlarr:9696
    api_key: "<prowlarr key>"
    download_client: qbittorrent
    partial_download: true
search:                                     # the scheduled search loops (§5.5)
  upgrade_interval_hours: 24                # the Cutoff Unmet loop
  upgrade_batch_size: 50                    # songs per run, to be polite to the network
  search_on_add: true                       # queue a SongSearch the moment a song is added
  torrents_before_youtube: false            # true: Soulseek, then torrents and usenet, then YouTube. Also a switch on Settings > Indexers; env APP__SEARCH__TORRENTS_BEFORE_YOUTUBE
  best_quality_first: false                 # true: ask the next source until a file meets the profile's cutoff, and take the better quality before the higher score. Also a switch on Settings > Indexers; env APP__SEARCH__BEST_QUALITY_FIRST
  max_container_size_mb: 1500               # a usenet post that downloads whole larger than this is rejected; a post trimmed to the wanted tracks and a torrent are not held to it
import:
  fake_lossless_check: reject               # reject | off: refuse a lossless file whose spectrum shows a lossy encoder's low-pass (an MP3 in a FLAC)
  container_staging_path: /data/downloads/containers  # a finished torrent file is hard-linked here (keep it on the client's filesystem), a usenet file moved here
  clean_leftover_folders: true               # after an import, remove what the download left behind: a usenet job's folder (SABnzbd never deletes a completed job's) and Wondarr's own download folders, even with a partial or sidecar still in them; a torrent's data is never touched. Also a switch on Settings > Download clients
  remove_finished_torrents: false            # delete a torrent Wondarr added, and its data, once qBittorrent has stopped it at its seeding goal, or when its download was given up; a torrent stopped short of a goal, without one, or added by you is kept. Also a switch on Settings > Download clients. Env: APP__IMPORT__REMOVE_FINISHED_TORRENTS
music_videos:                              # opt-in music videos, one per song (ADR-0014; LIBRARY_OUTPUT §7.10). Env: APP__MUSIC_VIDEOS__ENABLED, ...
  enabled: false                           # off: no video column, no actions, no task, and the API answers 409
  root_path: /data/music-videos            # default: <media root>/music-videos (WONDARR_MEDIA_ROOT moves it); config.yml, APP__ and the UI win. A folder of its own: absolute, outside /config and every library and reference library; it carries .wondarr-library like a library root. On needs a usable folder, and in a container it must sit on a mounted volume (/data/music-videos is only the default if you mount a folder there)
  layout: folder                           # folder | beside_track (next to the song's audio file; a song held only by a reference library falls back to root_path)
  naming_template: "{Artist}/{Artist} - {Title}"  # under root_path, no extension; only {Artist}, {AlbumArtist}, {Title}, {Album}, {Year}
  beside_track_suffix: "-video"            # added to the audio file's name under beside_track
  max_height:                              # tallest picture to download, in pixels; unset means no cap
  write_nfo: true                          # a Kodi/Jellyfin .nfo beside the video
  write_thumbnail: true                    # <name>-thumb.jpg beside the video
  scheduled_search_enabled: false          # the "Find missing music videos" task; confident matches only, off by default
  scheduled_search_interval_hours: 24      # how often that task runs
  scheduled_search_limit: 25               # songs one run of the scheduled task may search for; a fruitless song is skipped for 30 days
libraries:
  - name: Plexamp
    root: /data/music
    layout: plexamp
    album_policy: fewest_albums              # fewest_albums | singles_only | original_album | single_release
    min_tracks_per_real_album: 2
    naming: "{Album Artist Name}/{Album Title}[ ({Release Year})]/{medium:0}{track:00} - {Track Title}"
    sidecars: { cover_jpg: true, lrc: true, artist_jpg: false }
    plex: { url: http://plex:32400, token: "<token>", section: Music, path_map: { "/data/music": "/music" } }
reference_libraries:
  - name: My existing music
    root: /data/music-old
    mode: reference                          # reference | adopt
quality_profiles:
  default: Standard 320                     # cutoff MP3-320; AAC-256 and FLAC allowed; upgrades on
```

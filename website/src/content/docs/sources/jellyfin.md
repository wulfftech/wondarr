---
title: Jellyfin
description: Connect Wondarr to Jellyfin so new songs are scanned as they arrive.
---

Wondarr tells Jellyfin which folders changed, so a new song shows up without a full library scan. It works with Jellyfin 10.8 and later.

## Connect

1. In Jellyfin, open **Dashboard → API Keys** and create a key for Wondarr.
2. In Wondarr, open **Settings → Jellyfin**. Enter the **URL**, for example `http://jellyfin:8096`, and the **API key**.
3. Under **Library folder in Jellyfin**, enter the path Jellyfin uses for each Wondarr library. If Wondarr has the library at `/data/music` and your Jellyfin container mounts the same folder at `/music`, enter `/music`. Leave it empty when both see the same path.
4. Press **Test**. It names the server and its version, and marks any library folder that is in no Jellyfin library.
5. Press **Save**.

## When songs appear

Wondarr waits for 10 seconds without a new import (60 seconds at most), then sends Jellyfin the changed folders in one request. Jellyfin waits about another minute before it scans them. Upgrades, moves, conversions and deletions are sent the same way.

A request that fails is tried three times, a minute apart. After that it becomes a health warning, and Jellyfin finds the song on its next library scan.

## Playlists

Wondarr does not create Jellyfin playlists.

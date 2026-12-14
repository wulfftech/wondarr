---
title: Navidrome
description: Connect Wondarr to Navidrome so new songs are scanned as they arrive.
---

Wondarr asks Navidrome for a quick scan after it changes the library. A quick scan reads only the folders that changed.

Navidrome also watches its music folder by itself. Connect it when that does not work for you, as is common with network shares, or when you have turned the watcher off.

## Connect

1. Open **Settings → Navidrome** and enter the **URL**, for example `http://navidrome:4533`.
2. Enter the **Username** and **Password** of a Navidrome admin. Only an admin can start a scan.
3. Press **Test**, then **Save**.

There is no path to set: the scan covers every Navidrome library.

## When songs appear

Wondarr waits for 10 seconds without a new import (60 seconds at most), then asks for one scan. If Navidrome is already scanning, Wondarr waits for that scan to end and asks again. A request that fails is tried three times, a minute apart, and then becomes a health warning.

## Playlists

Tick **Write an .m3u8** on an [import list](/wondarr/library/import-lists/) and Wondarr writes the playlist into the library's `Playlists` folder. Navidrome imports playlist files it finds in its music folder.

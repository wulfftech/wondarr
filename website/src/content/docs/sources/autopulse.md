---
title: autopulse
description: Connect Wondarr to autopulse so it scans Jellyfin, Plex and the rest on another host.
---

Wondarr tells [autopulse](https://github.com/dan-online/autopulse) which folders changed, and autopulse scans the media servers it manages. Use it when those servers run on another host, or when you want one place to schedule scans for all of them.

## Connect

1. In autopulse's configuration, add a `manual` trigger and a target. The name of the trigger is the **Trigger** you enter in Wondarr.

   ```yaml
   auth:
     username: admin
     password: change-me

   triggers:
     wondarr:
       type: manual

   targets:
     jellyfin:
       type: jellyfin
       url: http://jellyfin:8096
       token: "<API_KEY>"
   ```

2. In Wondarr, open **Settings → autopulse**. Enter the **URL**, for example `http://autopulse:2875`, and the **Username** and **Password** from autopulse's `auth` section. Leave both empty when autopulse has authentication switched off.
3. Enter the **Trigger**: the name from step 1. It defaults to `wondarr`.
4. Under **Library folder in autopulse**, enter the path autopulse uses for each Wondarr library. If Wondarr has the library at `/data/music` and autopulse mounts the same folder at `/music`, enter `/music`. Leave it empty when both see the same path. autopulse's own `rewrite` setting on the trigger does the same job, if you prefer to keep the mapping there.
5. Press **Test**. It checks the address, the login and the trigger name without starting a scan.
6. Press **Save**.

## When folders are sent

Wondarr waits for 10 seconds without a new import (60 seconds at most), then sends autopulse one request per changed folder. Upgrades, moves, conversions and deletions are sent the same way. A library with more than 25 changed folders sends its root once.

A request that fails is tried three times, a minute apart. After that it becomes a health warning. A refused login is not retried.

autopulse applies its own `timer` and filters before it scans.

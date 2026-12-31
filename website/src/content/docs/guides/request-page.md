---
title: Request page
description: Let people at home ask for songs, albums and artists with their Plex account, without giving them the app.
---

The request page lets people at home ask for music without using Wondarr itself. They sign in with their own Plex account, search, and press **Request**. You approve or decline. It is off by default.

The page is made for the home network. Do not publish it to the internet.

## Requests by Wondarr users

People who sign in to Wondarr itself can request without Plex. It is on by default: switch **Requests by Wondarr users** off under **Settings → Requests**. Their requests wait in the same queue, with the same limits and approval, and each person appears under **Requesters** after their first use. **Access** off stops their requests; they can still sign in. No Plex server is needed.

The rest of this page is about the separate request page at `/request`.

## Turn it on

1. Sign in to Plex and select your server under [**Settings → Plex**](/wondarr/sources/plex/). Requesters are checked against that server.
2. Open **Settings → Requests**, switch **Request page** on and press **Save**.
3. Give people the address: `http://your-server:1077/request`.

The same page sets the **Quality profile** and **Library** requested songs get, and what a new requester starts with.

## Require a login for the app itself

By default Wondarr opens without a login on the home network. Anyone who can open the request page could then open the whole app at the same address. **System → Status** warns about this while the page is on. To require a login, set this in `config.yml` and restart:

```yaml
server:
  auth: forms
  auth_required: enabled
```

With `auth: external`, your proxy has to ask for a login on every path except `/request`, and requesters must not be able to reach Wondarr's own port. Wondarr trusts everyone who arrives with `auth: external`, so `http://your-server:1077/` opened directly is the whole app, without a login. Health cannot see this and reads OK. Block the port in your firewall for everything but the proxy, and give people the proxy's address.

## Who gets in

A Plex account gets in when your Plex server is shared with it, or owned by it. The server has to be running: Wondarr asks it too. The first sign-in is enough; there is nothing to set up per person. Wondarr keeps the account's id and name, not its Plex token. A sign-in lasts 30 days.

A managed Plex Home profile without its own Plex login cannot sign in.

## What can be requested

| Tab | A request adds |
|---|---|
| Songs | That song. |
| Albums | Every song of the album's default release that you do not have yet. |
| Artists | The artist's ten most played songs on Deezer. Fewer when there are fewer. The list is fixed when the request is made. |

## The weekly limit

Each person can request a number of songs in seven days: 20 to start with, 0 for no limit. An album or artist counts as the songs it would add. Declined and cancelled requests do not count.

## Approve and decline

**Requests** appears in the navigation while either way of requesting is on, with the number that wait.

- **Pending** has **Approve** and **Decline**. If several people asked for the same thing, one answer settles all of them.
- **History** shows what became of each request.
- **Requesters** has a row per person. **Approval** is **Ask** (you decide each time) or **Auto** (approved at once). **Songs per week** is their limit. **Access** off signs a Plex requester out and keeps them out; for a Wondarr user it only stops their requests.

An approved song is searched for like any other. If nothing could be added, the request returns to **Pending** with the reason.

To be told about new requests, tick **On request** on a [notification](/wondarr/operations/notifications/). One person causes at most five an hour.

## What each status means

| Status | Meaning |
|---|---|
| Requested | Waits for you. The requester can still cancel it. |
| Approved | Being added. |
| Searching | In Wondarr, and at least one song has no file yet. |
| Available | Every song has a file. |
| Partial | What could be added has a file, and at least one song could not be added. It can be requested again. |
| Declined | Turned down. It can be requested again. |
| Removed | Added, and all its songs were deleted since. Only you see this. |

A requester never sees your library. A search result only says whether that song is available.

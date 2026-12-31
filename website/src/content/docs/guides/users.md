---
title: Users and access
description: Give each person their own sign-in to Wondarr, at Read, Manage or Admin.
---

Each person can have their own sign-in, at one of three levels.

| Level | May |
|---|---|
| **Read** | Browse the library, play previews, ask for music and see their own requests |
| **Manage** | Also add, search, edit and delete songs, match files, and settle requests |
| **Admin** | Everything, including Settings, System, users and the API key |

The login Wondarr already had becomes the first Admin, with the same password.

More than one user needs the login required everywhere. With the login off, or skipped for your own network, everyone who reaches Wondarr that way counts as Admin. The API key counts as Admin too.

## Add a user

In **Settings → Users**, press **Add user**, type a username and pick the level. Then:

- **Password link:** copy the link and give it to the person. They choose their own password. The link works once, for seven days, and is shown only once.
- **Set password:** type one yourself.

For a forgotten password, choose **Reset password** in that person's menu. The old password works until the new link is used.

A person changes their own password under the person icon at the top right.

## Change or remove

Pick another level in the **Access** column, or switch **Enabled** off. Both apply to the person's next click. **Remove** deletes the user and their requests; the songs stay.

There is always an Admin with a password in Wondarr, so nobody is locked out while the domain is away. That last one cannot be removed, switched off or lowered.

## Domain and proxy users

People allowed through a [domain](/wondarr/guides/domain-sign-in/) or a [proxy](/wondarr/guides/proxy-sign-in/) appear in the list after their first sign-in. Their level is **From list**: the one on the allowed list. A level picked here wins over the list. Somebody taken off the list can no longer come in through the domain or proxy; one who also has a Wondarr password can still use that, until you switch **Enabled** off.

## Merge with a domain account

So that one person is not two users, choose **Merge with domain account…** in their menu and pick the account. They keep their level and requests, and can sign in either way. Switch **Keep Wondarr password** off to leave only the domain sign-in. **Separate** undoes a merge for a user who still has a Wondarr password.

## What Read users see

The library, and **Request**: search for a song, album or artist, ask for it, and follow it under **My requests**. The limits, approval and queue are those of the [request page](/wondarr/guides/request-page/). To switch it off, turn off **Requests by Wondarr users** in **Settings → Requests**.

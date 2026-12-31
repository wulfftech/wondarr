---
title: Sign in with a domain account
description: Let people sign in to Wondarr with their Windows or Samba domain account, and on a domain PC without typing.
---

If your PCs are in a Windows or Samba domain, people can sign in to Wondarr with the same username and password. On a domain PC they can sign in without typing anything.

It works beside Wondarr's own login, which stays as the way in when the domain is down.

## Before you start

- **https.** Open Wondarr through a reverse proxy with a certificate. Domain passwords are not taken over plain http.
- **A full address**, such as `wondarr.example.lan`. For Windows sign-in, give it an address (A) record in DNS. With an alias (CNAME) the browser may ask the domain for the wrong name.
- **DNS.** Wondarr finds the domain through DNS, so the container has to use a DNS server that knows it. In Docker Compose, add your domain controller under `dns:`.
- **The clock** within five minutes of the domain's.
- **Ports** 53, 88, 389 and 464 from Wondarr to the domain controller.

## Connect

In **Settings → General**, open Wondarr by its https address and go to **Domain**. If there is a **Require the login everywhere** button, press it first: with the login skipped for your own network, a list of allowed people would keep nobody out.

There are two ways, with the same result: a computer account named `WONDARR`, with a long random password only Wondarr knows.

| Way | What you do |
|---|---|
| **Join domain** | Type a domain username and password. Wondarr uses them once and does not keep them. |
| **Use a command** | Press **Make command**, run it in PowerShell, then press **Connect**. Wondarr changes the password in the command straight away. If the domain wants passwords kept for a day first, Windows sign-in waits until then. |

Both ways need a domain admin, or an account that can manage computer accounts. The right that lets any user add a PC or two is not enough, because Wondarr also registers its web address. To let somebody who is not a domain admin do it, delegate these on the container new computers go in (**Computers**, unless your domain changed it): create and delete computer objects, and full control of the computer objects in it.

On a Samba domain, use **Join domain**.

**Web addresses** are the names people open Wondarr by. They are needed for Windows sign-in, and changing them later needs such an account again.

Then add the **Allowed groups and users**, pick a [level](/wondarr/guides/users/) for each (new ones start at Read) and press **Save**. **Add a group or user** lists your domain's groups and users; type part of a name to narrow it. Disabled users and built-in groups such as Administrators are not listed. Members of a group inside an allowed group count too. A person in several allowed groups gets the highest level of them; a level set on the person in **Settings → Users** wins over the groups.

## Sign in

On the login page, leave **Domain** picked and type the domain username as `name`, `DOMAIN\name` or `name@example.lan`. For a user with a password in Wondarr, pick **Local**. The password goes only where you picked.

## Windows sign-in

Switch on **Windows sign-in** and save. A browser on a domain PC then goes straight in. Everywhere else, and when Windows sign-in is refused, you get the login page. After **Sign out** you get the login page too, so you can sign in as somebody else. Open Wondarr a minute or more later and it signs you in again.

The browser has to be told that it may sign in to this address:

- **Edge and Chrome:** set the policy `AuthServerAllowlist` to `wondarr.example.lan`, for example with Group Policy.
- **Firefox:** set `network.negotiate-auth.trusted-uris` to `https://wondarr.example.lan`.

Without that setting, in a private window and on a PC outside the domain you get the login page. You get it too when your proxy adds a Content-Security-Policy that stops inline scripts or `blob:` workers.

A person in very many groups has a large ticket. If the proxy answers with "400 Bad Request", let it take larger headers. In nginx: `large_client_header_buffers 4 32k;`.

## What people who come in this way can do

What their [level](/wondarr/guides/users/) allows. Admins from the domain see the API key and can back up and restore. Taking the level away does not take back a key they noted; change the key for that.

To turn an existing Wondarr user into the same person's domain account, [merge them](/wondarr/guides/users/#merge-with-a-domain-account).

Wondarr asks the domain again every 15 minutes. Somebody whose account is disabled, whose password changed or who left the group is signed out then. While the domain does not answer, sessions go on for up to a day.

## Wrong passwords

Wondarr counts wrong passwords for each domain account and stops one try before your domain would lock the account. The person can try again when the domain's own waiting time is over.

## When something does not work

Press **Test** under **Domain**.

| Result | What to do |
|---|---|
| Domain controller: Not found | The container's DNS server does not know the domain. |
| Domain controller: No answer | A firewall or a wrong name under **Domain controller**. |
| Domain controller: Clocks differ | Set the clock of the machine Wondarr runs on. |
| Account: Refused | The account was deleted or reset. Press **Leave domain** and connect again. Some domains delete computer accounts that look unused; exclude this one. |
| Account: Command password | The domain does not allow a new password yet. Wondarr keeps trying, and Windows sign-in waits. |
| Account: No AES | The account uses old encryption. Delete it in the domain and connect again. |
| Allowed groups and users: Missing | The group or user no longer exists. |
| Web addresses: Missing | The address is no longer registered. Press **Change** and save it again. |

## Leave

Press **Leave domain**. For each domain user, pick **Convert** (the default) or **Remove**. A converted user keeps their level and requests; one without a Wondarr password gets a link to choose one. Copy the links before you close the window: they work once, for seven days, and are shown only once. **Remove** deletes the user and their requests.

Type the login of a domain admin, or of an account that can manage computer accounts, and Wondarr deletes its own account in the domain. Without a login it stays there and you delete it.

After you leave and connect again, Windows sign-in can fail on a PC that used it before. The PC still holds a ticket for the old account, for up to 10 hours by default. Sign out of Windows and in again, or run `klist purge` on that PC. Typing the username and password works in the meantime.

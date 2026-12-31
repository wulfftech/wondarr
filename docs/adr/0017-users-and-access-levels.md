# ADR-0017: Users with three access levels

**Status:** Accepted · **Date:** 2026-12-31 · **Deciders:** owner · **Amends:** ADR-0015 (who may request), ADR-0016 (what a domain or proxy session may do)

## Context

- Wondarr has one stored login. Since ADR-0016 people also come in through a domain or a proxy, all with the same rights.
- A household needs people who only ask for music, people who look after the library, and somebody who runs the app.
- A login that existed before the domain should become the same person's domain account, not a second one.

## Decision

**One list of users**, the `account` table. A person has a password in Wondarr, a domain account, a proxy name, or a password and one of the others. The stored login moves into it as the first Admin. A domain or proxy person gets a row at their first sign-in.

**Three levels**

| Level | May |
|---|---|
| Read | Browse the library, play previews, request music and see their own requests |
| Manage | Also add, search, edit and delete songs, match files, and settle requests |
| Admin | Everything, including settings, system, users and the API key |

- **The server decides.** Every API action names its level. One that names none needs Admin, and a test lists them all.
- The API key, `auth: none`, `auth: external` and a caller let in without a login count as Admin, as before.
- Domain groups and users, and proxy users, are each allowed at a level; new ones start at Read. With several groups the highest counts. A level set on the user itself wins over the groups. Whoever leaves the list can no longer come in that way; a Wondarr password they also have goes on working until they are disabled.
- **There is always an Admin with a password in Wondarr**, so nobody is locked out while the domain is away. The last one cannot be removed, disabled, lowered or lose the password.
- More than one user needs `auth: forms` and `auth_required: enabled`, like ADR-0016.

**Domain / Local.** While a domain is connected the login page has the two as radio buttons, Domain first. The choice decides where the password goes; it is never tried at the other. A failed or refused Windows sign-in ends on this page.

**Merge.** An Admin links a user to a domain account. It stays one user with its level and requests; a row the domain account already had is folded in. The Wondarr password is kept unless the Admin says otherwise. A domain user who is not on the allowed list is added to it at the user's level.

**Leaving a domain.** Each domain user is converted to a Wondarr user (the default) or removed. A converted user keeps the level and requests. One without a Wondarr password gets a link to choose one: seven days, one use, shown once.

**Requests.** Signed-in users may request, with the same limits, approval and queue as the request page. A switch turns that off. It needs no Plex server; the separate `/request` page with Plex sign-in stays as it was.

## Consequences

- An Admin from the domain sees the API key and can back up and restore. Taking the level away does not take back a key they noted; change the key for that.
- `GET /initialize.json` says who is signed in and at what level, and gives the key to Admins only.
- Removing a user removes their requests; the songs stay.
- Going back to a version before this one needs the backup from before the upgrade, because the stored login has moved.

## References
`docs/adr/0015-request-page.md` · `docs/adr/0016-domain-and-proxy-sign-in.md` · `src/Wondarr.Api/Authentication/`

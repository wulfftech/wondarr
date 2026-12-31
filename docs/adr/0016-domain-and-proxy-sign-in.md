# ADR-0016: Sign in with a domain account, or through a proxy

**Status:** Accepted · **Date:** 2026-12-30 · **Deciders:** owner

## Context

- Wondarr has one stored login and no roles. Whoever passes it gets the whole app.
- `auth: external` trusts everyone who reaches the port. No proxy header is read, so Wondarr never knows who is asking.
- People with a Windows or Samba domain, or with Authelia, Authentik or a similar proxy, sign in twice or share one password.

## Decision

Two features, **Domain** and **Proxy sign-in**, each off by default and usable without the other. They sit beside the stored login, which stays as the way in when the domain or proxy is down.

**Rules for both**
- They work only with `auth: forms` and `auth_required: enabled`. If that changes later, both stop.
- Everyone who gets in has the whole app, except what would let them back in after they are taken off the list: the API key, backup download and restore, the stored login and the sign-in settings. Those need the stored login or the API key. Roles are out of scope; people who should only ask for songs use the request page (ADR-0015).

### The web app works on its session

The web app no longer sends the API key. A request passes when the session is good and it carries the token `/initialize.json` gave the page. That token keeps `/api` closed when a proxy signs people in but lets `/api` through for other tools, and stops another site's page from using a visitor's session. The event stream takes a short-lived token of its own.

### Domain

Works over https only.

- **Connect** with an admin's login, used once and never stored, or with a ready-made command an admin runs, after which Wondarr changes the password in it. Both end in one computer account with a long random password. A typed service-account password was left out: a weak one lets anyone in the domain work it out and forge sign-ins.
- A web address is registered only when no other account owns the name. An old account of Wondarr's own at the same address is deleted and made anew.
- **Allowed** are security groups and users, never none, stored by SID. Nested groups count.
- **Typed login:** `name`, `DOMAIN\name` or `name@domain`. The stored login's own name is only checked against the stored login. The password is checked with Kerberos and never sent, stored or logged. The answer counts only when the domain controller also proves itself with a ticket for Wondarr's own account.
- **Windows sign-in:** the login page of a desktop browser tries it by itself, except in the minute after signing out. It first asks from a shared worker, which gets a yes only where the browser signs in silently, so no browser puts up a password box of its own. A picture in a sandboxed frame was tried and left out: it gets no ticket where third-party cookies are blocked. Kerberos only, one use per ticket, for the address the browser used.
- The directory is read over LDAP with the Kerberos key as encryption, so the domain controller needs no certificate. It has to own a name that only a domain controller has.
- Wrong passwords are counted per account, however its name was typed, and stop one try before the domain would lock it.

### Proxy sign-in

- Wondarr makes a key that the proxy adds as a header. The name in the user header counts only beside it.
- Before it switches on, the settings page sends a made-up name through the proxy: the key has to arrive and the name must not.
- Allowed users are listed by name, never none.

### Sessions

- Seven days at most, not extended by use.
- A domain session is checked again every 15 minutes (the account exists, is enabled, has the same password, is still allowed) and goes on for up to 24 hours while the domain cannot be reached.
- Taking somebody off a list, a new key, leaving the domain or switching a feature off ends the sessions it started. Whoever is still allowed signs in again.

### What is stored

Settings are in the `setting` table. The computer account's password and the proxy key are encrypted with the key ring in `/config/asp`, which backups leave out: a backup restored on a new install has to connect again.

## Consequences

- One new dependency, Kerberos.NET (MIT, managed code), and our own small LDAP client. No new packages in the Docker image.
- The container has to resolve the domain, and its clock has to be within five minutes of the domain's.
- PCs need a browser policy for Windows sign-in (`AuthServerAllowlist` in Edge and Chrome). Wondarr cannot set it.
- One domain. Trusted domains and forests are not covered.
- `scripts/ad-lab.sh` tests the domain code against a throwaway Samba domain. CI runs only the tests that need none.

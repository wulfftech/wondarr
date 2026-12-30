---
title: Sign in through a proxy
description: Let Authelia, Authentik or another sign-in proxy sign people in to Wondarr, so nobody signs in twice.
---

A reverse proxy with its own sign-in, such as Authelia or Authentik, tells the app behind it who signed in by adding a header with the person's name. Wondarr can use that name instead of asking for its own login.

It works beside Wondarr's login. The login stays as the way in when the proxy is down, and for the things only it may do.

## Switch it on

1. In **Settings → General**, set a username and password under **Login** if you have none.
2. Under **Proxy sign-in**, press **Require the login everywhere** if the button is there. With the login skipped for your own network, a list of allowed people would keep nobody out.
3. Press **Copy key** and add the header to the proxy, in the place that asks for the sign-in. See the examples below.
4. Set **User header** to the header your proxy sends the name in: `Remote-User` for Authelia, `X-authentik-username` for Authentik.
5. Add the **Allowed users**, by the name the proxy sends.
6. Open Wondarr through the proxy, switch on **Sign in through the proxy** and press **Save**.

Wondarr tests the proxy before it switches on. The test sends a request through the proxy with a made-up name in the user header. The key has to arrive, and the made-up name must not.

| Result | What to do |
|---|---|
| Key: Not received | Open Wondarr through the proxy, and add the header where the proxy passes requests on to Wondarr. |
| User header: Missing | The proxy sends no name, or sends it in another header. |
| User header: Not overwritten | The proxy lets a visitor choose the name. Set it to always write the header itself. |

## Add the key

Add it only where the proxy asks for a sign-in. Leave it out of a path or a site that people can reach without one.

**Nginx and Nginx Proxy Manager**, in the same `location` as `auth_request`. Most set-ups have all but the last line already:

```nginx
auth_request_set $user $upstream_http_remote_user;
proxy_set_header Remote-User $user;
proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
proxy_set_header X-Wondarr-Proxy-Key "your-key";
```

Wondarr limits wrong passwords per address, and with the key it counts the address in `X-Forwarded-For`. Without that line a visitor could make one up.

**Caddy.** The first line inside `route` drops a name the visitor sends:

```text
wondarr.example.com {
    route {
        request_header -Remote-User
        forward_auth authelia:9091 {
            uri /api/authz/forward-auth
            copy_headers Remote-User
        }
        reverse_proxy wondarr:1077 {
            header_up X-Wondarr-Proxy-Key "your-key"
        }
    }
}
```

**Traefik**, as a second middleware after the sign-in one:

```yaml
http:
  middlewares:
    authelia:
      forwardAuth:
        address: http://authelia:9091/api/authz/forward-auth
        authResponseHeaders: [Remote-User]
    wondarr-key:
      headers:
        customRequestHeaders:
          X-Wondarr-Proxy-Key: your-key
```

## What people who come in this way can do

Everything in the app, except what would let them back in after you take them off the list: they do not see the API key, and cannot download or restore a backup, change Wondarr's own login, or change the sign-in settings. For those, sign in with Wondarr's own login: **Settings → General → Sign in with Wondarr's own login**.

For someone who should only ask for songs, use the [request page](/wondarr/guides/request-page/) instead. It has its own list of people: taking somebody off the list here does not take them off that one.

A session lasts seven days at most. It ends at once when you take the person off the list, make a new key or switch proxy sign-in off, and when the proxy names somebody else.

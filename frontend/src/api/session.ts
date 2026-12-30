import { INITIALIZE_PATH } from './bootstrap';

/**
 * What every API request carries in place of the API key: it tells the API to use the browser's session. Another
 * site's page cannot add it, so it cannot use the session (see `WebSessionAuthenticationHandler` in the API host).
 */
export const SESSION_HEADERS: Readonly<Record<string, string>> = { 'X-Wondarr-Client': 'web' };

let checking: Promise<void> | null = null;

async function reloadWhenSignedOut(): Promise<void> {
  try {
    const response = await fetch(new URL(INITIALIZE_PATH, document.baseURI).toString(), {
      headers: { Accept: 'application/json' },
      credentials: 'same-origin',
      cache: 'no-store',
    });

    if (response.status === 401 || response.status === 403) {
      // The server answers the page itself with the login page, and brings the person back here afterwards.
      window.location.reload();
    }
  } catch {
    // The app is unreachable, which is not the same as signed out: the pages show their own errors.
  }
}

/**
 * Called when the API answers 401. Asks the server whether the session has ended before leaving the page, so an
 * API that refuses for another reason cannot make the page reload for ever. Many requests fail together when a
 * session ends; they share one check.
 */
export function handleUnauthorized(): Promise<void> {
  checking ??= reloadWhenSignedOut().finally(() => {
    checking = null;
  });

  return checking;
}

/** `fetch` for the API calls the generated client cannot make: on the session, and watching for its end. */
export async function sessionFetch(url: string, init: RequestInit = {}): Promise<Response> {
  const response = await fetch(url, {
    ...init,
    headers: { ...(init.headers as Record<string, string> | undefined), ...SESSION_HEADERS },
    credentials: 'same-origin',
  });

  if (response.status === 401) {
    void handleUnauthorized();
  }

  return response;
}

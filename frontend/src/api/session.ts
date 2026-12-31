import { INITIALIZE_PATH, type AppConfig } from './bootstrap';

/**
 * How the web UI calls the API: on the browser's session, with the token `initialize.json` gave the page. The token
 * shows the API that the page got in by the front door; another site's page can neither read it nor send the header
 * (see `WebSessionAuthenticationHandler` in the API host).
 */
const CLIENT_HEADER = 'X-Wondarr-Client';

/** The tokens that replaced a page's first one, by its configuration. */
const renewed = new WeakMap<AppConfig, string>();

let checking: Promise<void> | null = null;

/** How many things on screen would be lost by leaving the page. */
let holds = 0;

/**
 * Keeps an ended session from reloading the page while something on it is shown only once (a password link).
 * Returns the release.
 */
export function keepPage(): () => void {
  holds += 1;

  return () => {
    holds -= 1;
  };
}

/** The headers every API request carries in place of the API key. */
export function sessionHeaders(config: AppConfig): Record<string, string> {
  return { [CLIENT_HEADER]: renewed.get(config) ?? config.clientToken };
}

async function renewOrReload(config: AppConfig): Promise<void> {
  try {
    const response = await fetch(new URL(INITIALIZE_PATH, document.baseURI).toString(), {
      headers: { Accept: 'application/json', ...sessionHeaders(config) },
      credentials: 'same-origin',
    });

    if (response.status === 401 || response.status === 403) {
      if (holds > 0) {
        return;
      }

      // The server answers the page itself with the login page, and brings the person back here afterwards.
      window.location.reload();
    } else if (response.ok) {
      const { clientToken } = (await response.json()) as Partial<AppConfig>;

      if (typeof clientToken === 'string') {
        renewed.set(config, clientToken);
      }
    }
  } catch {
    // The app is unreachable, or a proxy in front of it has its own sign-in page: the pages show their own errors.
  }
}

/**
 * Called when the API answers 401. Asks the server whether the session has ended before leaving the page: when only
 * the token had ended it takes the new one, and an API that refuses for another reason cannot make the page reload
 * for ever. Many requests fail together when a session ends; they share one check.
 */
export function handleUnauthorized(config: AppConfig): Promise<void> {
  checking ??= renewOrReload(config).finally(() => {
    checking = null;
  });

  return checking;
}

/** `fetch` for the API calls the generated client cannot make: on the session, and watching for its end. */
export async function sessionFetch(config: AppConfig, url: string, init: RequestInit = {}): Promise<Response> {
  const response = await fetch(url, {
    ...init,
    headers: { ...(init.headers as Record<string, string> | undefined), ...sessionHeaders(config) },
    credentials: 'same-origin',
  });

  if (response.status === 401) {
    void handleUnauthorized(config);
  }

  return response;
}

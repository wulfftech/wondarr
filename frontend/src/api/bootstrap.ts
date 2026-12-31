import { isAccessLevel, type AccessLevel } from './access';
import { ApiError } from './errors';

// from the contract, replace with schema.d.ts
/** Who `initialize.json` says is signed in. */
export interface CurrentUser {
  /** `null` for a caller without an account. */
  id: number | null;
  name: string | null;
  access: AccessLevel;
  source: 'local' | 'domain' | 'proxy' | 'none';
  hasPassword: boolean;
}

/** What `initialize.json` hands the SPA (see `InitializeController` in the API host). */
export interface AppConfig {
  /** The API root, including the URL base, e.g. `/wondarr/api/v1`. */
  apiRoot: string;
  /** What every API request carries (see `session.ts`). Never log this. */
  clientToken: string;
  /**
   * The API key, for the settings page to show; `null` for a session that may not have it. The web UI itself
   * works on its session (see `session.ts`) and never sends the key. Never log this.
   */
  apiKey: string | null;
  /** Who is signed in and at what level. */
  user: CurrentUser;
  /** The configured URL base, or an empty string for the site root. */
  urlBase: string;
  /** The display name of this instance. */
  instanceName: string;
  /** The running build's informational version. */
  version: string;
}

/** The relative URL of the bootstrap payload: relative, so it follows the document's URL base. */
export const INITIALIZE_PATH = 'initialize.json';

/** The relative URL of the server-rendered login page. */
export const LOGIN_PATH = 'login';

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null;
}

function readString(source: Record<string, unknown>, key: string): string {
  const value = source[key];

  if (typeof value !== 'string') {
    throw new TypeError(`initialize.json is missing "${key}".`);
  }

  return value;
}

function readUser(value: unknown): CurrentUser {
  if (!isRecord(value) || !isAccessLevel(value.access)) {
    throw new TypeError('initialize.json is missing "user".');
  }

  const source = value.source;

  return {
    id: typeof value.id === 'number' ? value.id : null,
    name: typeof value.name === 'string' ? value.name : null,
    access: value.access,
    source: source === 'local' || source === 'domain' || source === 'proxy' ? source : 'none',
    hasPassword: value.hasPassword === true,
  };
}

/** The relative URL that ends the session and lands on the login page. */
export const LOGOUT_PATH = 'logout';

/** Sends the browser to the login page, keeping the URL base, then reports that it did. */
export function redirectToLogin(): void {
  window.location.assign(new URL(LOGIN_PATH, document.baseURI).toString());
}

/**
 * Fetches and validates `initialize.json`.
 *
 * The payload is guarded by the UI policy, so a session that has expired comes back as a 401 or as
 * a redirect to the login page; both send the browser to `login` rather than rendering a broken
 * shell.
 *
 * @throws {ApiError} when the payload is missing or the request failed.
 */
export async function loadAppConfig(fetchImpl: typeof fetch = fetch): Promise<AppConfig> {
  const response = await fetchImpl(new URL(INITIALIZE_PATH, document.baseURI).toString(), {
    headers: { Accept: 'application/json' },
    credentials: 'same-origin',
  });

  if (response.status === 401 || (response.redirected && isLoginUrl(response.url))) {
    redirectToLogin();
    throw new ApiError(response.status, 'Signing in is required.');
  }

  if (!response.ok) {
    throw new ApiError(response.status, 'The web UI could not load its configuration.');
  }

  const payload: unknown = await response.json();

  if (!isRecord(payload)) {
    throw new TypeError('initialize.json is not an object.');
  }

  return {
    apiRoot: readString(payload, 'apiRoot'),
    clientToken: readString(payload, 'clientToken'),
    // Only an Admin is given the key.
    apiKey: payload.apiKey === null || payload.apiKey === undefined ? null : readString(payload, 'apiKey'),
    user: readUser(payload.user),
    urlBase: readString(payload, 'urlBase'),
    instanceName: readString(payload, 'instanceName'),
    version: readString(payload, 'version'),
  };
}

function isLoginUrl(url: string): boolean {
  try {
    return new URL(url).pathname.replace(/\/+$/, '').endsWith(`/${LOGIN_PATH}`);
  } catch {
    return false;
  }
}

import createClient, { type Middleware } from 'openapi-fetch';
import type { AppConfig } from './bootstrap';
import type { paths } from './schema';
import { handleUnauthorized, sessionHeaders } from './session';

/** The openapi-fetch client, typed from the generated schema. */
export type ApiClient = ReturnType<typeof createClient<paths>>;

/** The absolute origin every API URL is built from: the page's origin plus the URL base. */
export function apiOrigin(config: AppConfig): string {
  return new URL(config.urlBase || '/', window.location.origin).toString().replace(/\/+$/, '');
}

/** Makes every request on the browser's session, and notices when that has ended. */
function sessionMiddleware(config: AppConfig): Middleware {
  return {
    onRequest({ request }) {
      for (const [name, value] of Object.entries(sessionHeaders(config))) {
        request.headers.set(name, value);
      }

      return request;
    },
    onResponse({ response }) {
      if (response.status === 401) {
        void handleUnauthorized(config);
      }

      return undefined;
    },
  };
}

/**
 * Creates the client every hook uses. The base URL is the origin plus the URL base, so the same
 * build works at the site root and behind any URL base.
 */
export function createApiClient(config: AppConfig): ApiClient {
  const client = createClient<paths>({ baseUrl: apiOrigin(config) });
  client.use(sessionMiddleware(config));

  return client;
}

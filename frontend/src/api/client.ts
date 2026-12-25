import createClient, { type Middleware } from 'openapi-fetch';
import type { AppConfig } from './bootstrap';
import type { paths } from './schema';

/** The openapi-fetch client, typed from the generated schema. */
export type ApiClient = ReturnType<typeof createClient<paths>>;

/** The absolute origin every API URL is built from: the page's origin plus the URL base. */
export function apiOrigin(config: AppConfig): string {
  return new URL(config.urlBase || '/', window.location.origin).toString().replace(/\/+$/, '');
}

/** Adds the API key the *arr convention expects to every request. */
function apiKeyMiddleware(config: AppConfig): Middleware {
  return {
    onRequest({ request }) {
      request.headers.set('X-Api-Key', config.apiKey);

      return request;
    },
  };
}

/**
 * Creates the client every hook uses. The base URL is the origin plus the URL base, so the same
 * build works at the site root and behind any URL base.
 */
export function createApiClient(config: AppConfig): ApiClient {
  const client = createClient<paths>({ baseUrl: apiOrigin(config) });
  client.use(apiKeyMiddleware(config));

  return client;
}

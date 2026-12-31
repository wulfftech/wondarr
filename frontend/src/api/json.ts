import { apiOrigin } from './client';
import type { AppConfig } from './bootstrap';
import { ApiError, FieldsError } from './errors';
import { sessionFetch } from './session';

/**
 * Calls an API path that `schema.d.ts` does not describe yet. A validation problem keeps its fields;
 * any other refusal says what the server's `title` says.
 */
export async function apiJson<T>(
  config: AppConfig,
  path: string,
  fallback: string,
  method = 'GET',
  body?: unknown,
): Promise<T> {
  const response = await sessionFetch(config, `${apiOrigin(config)}${path}`, {
    method,
    headers:
      body === undefined
        ? { Accept: 'application/json' }
        : { Accept: 'application/json', 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await response.text();

  if (response.ok) {
    return (text === '' ? undefined : JSON.parse(text)) as T;
  }

  let problem: unknown;

  try {
    problem = JSON.parse(text);
  } catch {
    problem = undefined;
  }

  if (response.status === 400) {
    throw new FieldsError(response.status, problem, fallback);
  }

  const title = typeof problem === 'object' && problem !== null ? (problem as { title?: unknown }).title : null;

  throw new ApiError(response.status, typeof title === 'string' && title !== '' ? title : fallback);
}

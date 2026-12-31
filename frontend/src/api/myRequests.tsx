import { useMemo, type ReactNode } from 'react';
import { problemText, RequestApiContext, RequestApiError, type RequestApi } from '../request/api';
import { apiOrigin } from './client';
import { useAppConfig } from './context';
import { sessionFetch } from './session';

/** The main app's way into the request screens: `/api/v1/myrequest`, on the signed-in session. */
export function MyRequestApiProvider({ children }: { children: ReactNode }) {
  const config = useAppConfig();
  const api = useMemo<RequestApi>(
    () => ({
      keys: ['myrequest'],
      call: async <T,>(path: string, method = 'GET', body?: unknown): Promise<T> => {
        // `requests` is the controller's own root; the other paths are the same as the request page's.
        const route = path.replace(/^requests/, '');
        const url = `${apiOrigin(config)}/api/v1/myrequest${route === '' || route.startsWith('/') ? '' : '/'}${route}`;
        let response: Response;

        try {
          response = await sessionFetch(config, url, {
            method,
            headers: body === undefined ? undefined : { 'Content-Type': 'application/json' },
            body: body === undefined ? undefined : JSON.stringify(body),
          });
        } catch {
          throw new RequestApiError(0, 'Wondarr did not answer. Try again.');
        }

        const text = await response.text();

        if (!response.ok) {
          throw new RequestApiError(response.status, problemText(text) ?? 'That did not work. Try again.');
        }

        return (text === '' ? undefined : JSON.parse(text)) as T;
      },
    }),
    [config],
  );

  return <RequestApiContext value={api}>{children}</RequestApiContext>;
}

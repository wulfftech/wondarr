import {
  useMutation,
  useQuery,
  useQueryClient,
  type UseMutationResult,
  type UseQueryResult,
} from '@tanstack/react-query';
import type { AccessLevel } from './access';
import { apiOrigin } from './client';
import { useApiClient, useAppConfig } from './context';
import { ApiError, FieldsError } from './errors';
import type { components } from './schema';
import { sessionFetch } from './session';

/** Sign-in by a reverse proxy that names the person in a header (Settings → General → Proxy sign-in). */

// from the contract, replace with schema.d.ts
export interface ProxyAllowed {
  name: string;
  access: AccessLevel;
}

// from the contract, replace with schema.d.ts
export type ProxySignIn = Omit<components['schemas']['ProxySignInResource'], 'allowedUsers'> & {
  allowedUsers: ProxyAllowed[];
};
export type ProxyCheckResult = components['schemas']['ProxyCheckResult'];

export interface ProxySignInUpdate {
  enabled: boolean;
  userHeader: string;
  allowedUsers: ProxyAllowed[];
}

export const PROXY_SIGN_IN_QUERY_KEY = ['proxy-sign-in'] as const;

/** The settings, the key included. */
export function useProxySignIn(): UseQueryResult<ProxySignIn, Error> {
  const client = useApiClient();

  return useQuery({
    queryKey: PROXY_SIGN_IN_QUERY_KEY,
    queryFn: async (): Promise<ProxySignIn> => {
      const { data, response } = await client.GET('/api/v1/config/proxy-sign-in');

      if (!response.ok || data === undefined) {
        throw new ApiError(response.status, 'The proxy sign-in settings could not be read.');
      }

      return data as unknown as ProxySignIn;
    },
  });
}

/** Saves the settings. Switching on is refused until a check has passed. */
export function useSaveProxySignIn(): UseMutationResult<ProxySignIn, Error, ProxySignInUpdate> {
  const client = useApiClient();
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: async (body: ProxySignInUpdate): Promise<ProxySignIn> => {
      const { data, error, response } = await client.PUT('/api/v1/config/proxy-sign-in', {
        // from the contract, replace with schema.d.ts: the cast goes once the schema has the levels.
        body: body as never,
      });

      if (!response.ok || data === undefined) {
        throw new FieldsError(response.status, error, 'The proxy sign-in settings could not be saved.');
      }

      return data as unknown as ProxySignIn;
    },
    onSuccess: (settings) => {
      queryClient.setQueryData(PROXY_SIGN_IN_QUERY_KEY, settings);
    },
  });
}

/** Makes a new key; the old one stops working at once. */
export function useNewProxyKey(): UseMutationResult<ProxySignIn, Error, void> {
  const client = useApiClient();
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: async (): Promise<ProxySignIn> => {
      const { data, response } = await client.POST('/api/v1/config/proxy-sign-in/key');

      if (!response.ok || data === undefined) {
        throw new ApiError(response.status, 'A new key could not be made.');
      }

      return data as unknown as ProxySignIn;
    },
    onSuccess: (settings) => {
      queryClient.setQueryData(PROXY_SIGN_IN_QUERY_KEY, settings);
    },
  });
}

/** A name no proxy would send. Not a secret, so `Math.random` will do where the page is not on https. */
function madeUpName(): string {
  const part = () => Math.random().toString(36).slice(2, 12).padEnd(10, '0');

  return `wondarr-test-${part()}${part()}`;
}

/** Sends a made-up name through the proxy, the way somebody trying to get in would, and hears what arrived. */
export function useCheckProxy(): UseMutationResult<ProxyCheckResult, Error, string> {
  const config = useAppConfig();

  return useMutation({
    mutationFn: async (userHeader: string): Promise<ProxyCheckResult> => {
      const probe = madeUpName();
      let response: Response;

      try {
        response = await sessionFetch(config, `${apiOrigin(config)}/login/proxy/check`, {
          method: 'POST',
          headers: { Accept: 'application/json', 'Content-Type': 'application/json', [userHeader]: probe },
          body: JSON.stringify({ userHeader, probe }),
        });
      } catch {
        // The browser refuses to send a header with an impossible name before the server can say so.
        throw new ApiError(0, 'The test request could not be sent.');
      }

      const body: unknown = await response.json().catch(() => undefined);

      if (!response.ok) {
        throw new FieldsError(response.status, body, 'The proxy could not be tested.');
      }

      return body as ProxyCheckResult;
    },
  });
}

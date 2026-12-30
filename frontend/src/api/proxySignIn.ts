import {
  useMutation,
  useQuery,
  useQueryClient,
  type UseMutationResult,
  type UseQueryResult,
} from '@tanstack/react-query';
import { apiOrigin } from './client';
import { useApiClient, useAppConfig } from './context';
import { ApiError } from './errors';
import type { components } from './schema';
import { sessionFetch } from './session';
import { firstMessage } from './update';

/** Sign-in by a reverse proxy that names the person in a header (Settings → General → Proxy sign-in). */

export type ProxySignIn = components['schemas']['ProxySignInResource'];
export type ProxyCheckResult = components['schemas']['ProxyCheckResult'];

export interface ProxySignInUpdate {
  enabled: boolean;
  userHeader: string;
  allowedUsers: string[];
}

export const PROXY_SIGN_IN_QUERY_KEY = ['proxy-sign-in'] as const;

/** A refused save, with the message of each field at fault. */
export class ProxySignInError extends ApiError {
  readonly fieldErrors: Record<string, string>;

  constructor(status: number, problem: unknown, fallback: string) {
    super(status, firstMessage(problem) ?? fallback);
    this.name = 'ProxySignInError';
    this.fieldErrors = {};

    const errors = typeof problem === 'object' && problem !== null ? (problem as { errors?: unknown }).errors : null;

    if (typeof errors === 'object' && errors !== null) {
      for (const [field, messages] of Object.entries(errors)) {
        if (Array.isArray(messages) && typeof messages[0] === 'string') {
          this.fieldErrors[field] = messages[0];
        }
      }
    }
  }
}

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

      return data;
    },
  });
}

/** Saves the settings. Switching on is refused until a check has passed. */
export function useSaveProxySignIn(): UseMutationResult<ProxySignIn, Error, ProxySignInUpdate> {
  const client = useApiClient();
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: async (body: ProxySignInUpdate): Promise<ProxySignIn> => {
      const { data, error, response } = await client.PUT('/api/v1/config/proxy-sign-in', { body });

      if (!response.ok || data === undefined) {
        throw new ProxySignInError(response.status, error, 'The proxy sign-in settings could not be saved.');
      }

      return data;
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

      return data;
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
        throw new ProxySignInError(response.status, body, 'The proxy could not be tested.');
      }

      return body as ProxyCheckResult;
    },
  });
}

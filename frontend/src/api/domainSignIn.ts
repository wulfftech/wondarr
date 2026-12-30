import {
  keepPreviousData,
  useMutation,
  useQuery,
  useQueryClient,
  type UseMutationResult,
  type UseQueryResult,
} from '@tanstack/react-query';
import { useApiClient } from './context';
import { ApiError, FieldsError } from './errors';
import type { components } from './schema';

/** Sign-in with an account of a Windows or Samba domain (Settings → General → Domain). */

export type DomainSignIn = components['schemas']['DomainSignInResource'];
export type DomainCheckItem = components['schemas']['DomainCheckItem'];
export type DomainMatch = components['schemas']['DomainMatch'];

export interface DomainPlace {
  domain: string;
  /** One domain controller, or `null` to find them through DNS. */
  controller: string | null;
  hosts: string[];
}

export interface AdminLogin {
  adminUsername: string;
  adminPassword: string;
}

export const DOMAIN_SIGN_IN_QUERY_KEY = ['domain-sign-in'] as const;

const REFUSED = 'The domain settings could not be changed.';

/** The settings. */
export function useDomainSignIn(): UseQueryResult<DomainSignIn, Error> {
  const client = useApiClient();

  return useQuery({
    queryKey: DOMAIN_SIGN_IN_QUERY_KEY,
    queryFn: async (): Promise<DomainSignIn> => {
      const { data, response } = await client.GET('/api/v1/config/domain-sign-in');

      if (!response.ok || data === undefined) {
        throw new ApiError(response.status, 'The domain settings could not be read.');
      }

      return data;
    },
  });
}

/** The groups and users of the domain with `term` in their names, or all of them. */
export function useDomainDirectory(term: string, enabled: boolean): UseQueryResult<DomainMatch[], Error> {
  const client = useApiClient();

  return useQuery({
    queryKey: ['domain-directory', term],
    enabled,
    retry: false,
    // The list stays up while the next one is on its way.
    placeholderData: keepPreviousData,
    queryFn: async ({ signal }): Promise<DomainMatch[]> => {
      const { data, error, response } = await client.GET('/api/v1/config/domain-sign-in/directory', {
        params: { query: { term } },
        signal,
      });

      if (!response.ok || data === undefined) {
        throw new FieldsError(response.status, error, 'The groups and users could not be read.');
      }

      return data;
    },
  });
}

interface Answer {
  data?: DomainSignIn | undefined;
  error?: unknown;
  response: Response;
}

/** A change that answers with the settings as they are afterwards. */
function useDomainChange<T>(
  send: (client: ReturnType<typeof useApiClient>, change: T) => Promise<Answer>,
): UseMutationResult<DomainSignIn, Error, T> {
  const client = useApiClient();
  const queryClient = useQueryClient();

  return useMutation({
    // An admin's password must not stay in the mutation cache once the request is over.
    gcTime: 0,
    mutationFn: async (change: T): Promise<DomainSignIn> => {
      const { data, error, response } = await send(client, change);

      if (!response.ok || data === undefined) {
        throw new FieldsError(response.status, error, REFUSED);
      }

      return data;
    },
    onSuccess: (settings) => {
      queryClient.setQueryData(DOMAIN_SIGN_IN_QUERY_KEY, settings);
    },
    // A join can fail after the account was made: Wondarr is connected then, and the page has to show that.
    onError: () => queryClient.invalidateQueries({ queryKey: DOMAIN_SIGN_IN_QUERY_KEY }),
  });
}

/** Joins with an admin's login, which the server uses once and forgets. */
export function useJoinDomain(): UseMutationResult<DomainSignIn, Error, DomainPlace & AdminLogin> {
  return useDomainChange((client, body) => client.POST('/api/v1/config/domain-sign-in/join', { body }));
}

/** Connects with the account the ready-made command created. */
export function useConnectDomain(): UseMutationResult<DomainSignIn, Error, void> {
  return useDomainChange((client) => client.POST('/api/v1/config/domain-sign-in/connect'));
}

/** Saves who may come in, and the Windows sign-in switch. */
export function useSaveDomainSignIn(): UseMutationResult<
  DomainSignIn,
  Error,
  { allowed: string[]; windowsSignIn: boolean }
> {
  return useDomainChange((client, body) => client.PUT('/api/v1/config/domain-sign-in', { body }));
}

/** Replaces the web addresses, with an admin's login. */
export function useSetDomainHosts(): UseMutationResult<DomainSignIn, Error, AdminLogin & { hosts: string[] }> {
  return useDomainChange((client, body) => client.POST('/api/v1/config/domain-sign-in/hosts', { body }));
}

/** Leaves the domain; with an admin's login the account there is deleted too. */
export function useLeaveDomain(): UseMutationResult<DomainSignIn, Error, AdminLogin> {
  return useDomainChange((client, body) => client.POST('/api/v1/config/domain-sign-in/leave', { body }));
}

/** Makes the command an admin can run instead of typing a login into Wondarr. */
export function useMakeDomainCommand(): UseMutationResult<string, Error, DomainPlace> {
  const client = useApiClient();

  return useMutation({
    mutationFn: async (body: DomainPlace): Promise<string> => {
      const { data, error, response } = await client.POST('/api/v1/config/domain-sign-in/command', { body });

      if (!response.ok || data === undefined) {
        throw new FieldsError(response.status, error, REFUSED);
      }

      return data.command;
    },
  });
}

/** Tests the connection. */
export function useTestDomain(): UseMutationResult<DomainCheckItem[], Error, void> {
  const client = useApiClient();

  return useMutation({
    mutationFn: async (): Promise<DomainCheckItem[]> => {
      const { data, error, response } = await client.POST('/api/v1/config/domain-sign-in/test');

      if (!response.ok || data === undefined) {
        throw new FieldsError(response.status, error, 'The domain could not be tested.');
      }

      return data;
    },
  });
}

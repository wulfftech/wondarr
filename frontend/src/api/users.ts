import {
  useMutation,
  useQuery,
  useQueryClient,
  type UseMutationResult,
  type UseQueryResult,
} from '@tanstack/react-query';
import type { AccessLevel } from './access';
import { useAppConfig } from './context';
import { DOMAIN_SIGN_IN_QUERY_KEY } from './domainSignIn';
import { apiJson } from './json';
import { PROXY_SIGN_IN_QUERY_KEY } from './proxySignIn';
import type { components } from './schema';

/** The people who may sign in (Settings → Users). */

/** The document writes every whole number as `number | string`; this one is always a number. */
export type User = components['schemas']['UserResource'] & { id: number };

/** The address is a path from the host's root, URL base included. */
export type PasswordLink = components['schemas']['PasswordLinkResource'];

export interface NewUser {
  username: string;
  access: AccessLevel;
  password?: string;
}

export interface UserChange {
  username?: string;
  access?: AccessLevel;
  inheritAccess?: boolean;
  enabled?: boolean;
}

export const USERS_QUERY_KEY = ['users'] as const;

export function useUsers(): UseQueryResult<User[], Error> {
  const config = useAppConfig();

  return useQuery({
    queryKey: USERS_QUERY_KEY,
    queryFn: () => apiJson<User[]>(config, '/api/v1/user', 'The users could not be read.'),
  });
}

/** A change to the list, which is read again when it is over. */
function useUserMutation<TChange, TResult>(
  send: (config: ReturnType<typeof useAppConfig>, change: TChange) => Promise<TResult>,
): UseMutationResult<TResult, Error, TChange> {
  const config = useAppConfig();
  const queryClient = useQueryClient();

  return useMutation({
    // A typed password or a password link must not stay in the mutation cache.
    gcTime: 0,
    mutationFn: (change: TChange) => send(config, change),
    // Merging, separating and removing change the allowed lists too.
    onSettled: () =>
      Promise.all(
        [USERS_QUERY_KEY, DOMAIN_SIGN_IN_QUERY_KEY, PROXY_SIGN_IN_QUERY_KEY].map((queryKey) =>
          queryClient.invalidateQueries({ queryKey }),
        ),
      ),
  });
}

export function useAddUser() {
  return useUserMutation((config, body: NewUser) =>
    apiJson<components['schemas']['UserCreatedResource']>(
      config,
      '/api/v1/user',
      'The user could not be added.',
      'POST',
      body,
    ),
  );
}

export function useUpdateUser() {
  return useUserMutation((config, { id, change }: { id: number; change: UserChange }) =>
    apiJson<User>(config, `/api/v1/user/${String(id)}`, 'The user could not be saved.', 'PUT', change),
  );
}

export function useRemoveUser() {
  return useUserMutation((config, id: number) =>
    apiJson<void>(config, `/api/v1/user/${String(id)}`, 'The user could not be removed.', 'DELETE'),
  );
}

export function usePasswordLink() {
  return useUserMutation((config, id: number) =>
    apiJson<PasswordLink>(
      config,
      `/api/v1/user/${String(id)}/password-link`,
      'A password link could not be made.',
      'POST',
    ),
  );
}

export function useMergeUser() {
  return useUserMutation((config, { id, sid, keepPassword }: { id: number; sid: string; keepPassword: boolean }) =>
    apiJson<User>(config, `/api/v1/user/${String(id)}/domain`, 'The accounts could not be merged.', 'POST', {
      sid,
      keepPassword,
    }),
  );
}

export function useSeparateUser() {
  return useUserMutation((config, id: number) =>
    apiJson<User>(config, `/api/v1/user/${String(id)}/domain`, 'The accounts could not be separated.', 'DELETE'),
  );
}

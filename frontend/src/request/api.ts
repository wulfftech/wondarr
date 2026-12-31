import {
  useMutation,
  useQuery,
  useQueryClient,
  type QueryClient,
  type UseMutationResult,
  type UseQueryResult,
} from '@tanstack/react-query';
import { createContext, use } from 'react';
import type { RequestStatus } from '../components/RequestStatusBadge';

/**
 * The request page's API (`RequestPageController`). The main app shows the same screens to a signed-in user by
 * handing them its own `call` through `RequestApiContext`.
 *
 * It is not in the OpenAPI document, which describes what
 * the API key opens, so its shapes are written out here. The session is a cookie the browser keeps to
 * itself; there is no key, and nothing here imports the main app's client.
 */

export type RequestKind = 'song' | 'album' | 'artist';

export interface SearchResult {
  kind: RequestKind;
  source: string;
  id: string;
  title: string;
  artist: string | null;
  coverUrl: string | null;
  durationMs: number | null;
  year: string | null;
  type: string | null;
  versions: string[];
  deezerId: number | null;
  isrc: string | null;
  /** What it reads as, or `null` when it can be requested. */
  status: RequestStatus | null;
}

export interface OwnRequest {
  id: number;
  kind: RequestKind;
  title: string;
  artist: string | null;
  coverUrl: string | null;
  status: RequestStatus;
  have: number;
  total: number;
  createdAt: string;
}

export interface Me {
  /** `null` without a limit. */
  songsLeft: number | null;
}

export type SignInStatus = 'pending' | 'expired' | 'refused' | 'signedIn';

/** A failed call, with the server's own words when it had any. */
export class RequestApiError extends Error {
  readonly status: number;

  constructor(status: number, message: string) {
    super(message);
    this.name = 'RequestApiError';
    this.status = status;
  }
}

const ME_KEY = ['me'] as const;
const REQUESTS_KEY = ['requests'] as const;

/** Calls the page's API, relative to the document's base so any URL base works. */
export async function call<T>(path: string, method = 'GET', body?: unknown): Promise<T> {
  let response: Response;

  try {
    response = await fetch(new URL(`api/${path}`, document.baseURI).toString(), {
      method,
      credentials: 'same-origin',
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
}

/** Where the shared screens send their calls, and what their cached answers are filed under. */
export interface RequestApi {
  call: <T>(path: string, method?: string, body?: unknown) => Promise<T>;
  keys: readonly string[];
}

export const RequestApiContext = createContext<RequestApi>({ call, keys: [] });

export function problemText(body: string): string | null {
  try {
    const { detail } = JSON.parse(body) as { detail?: unknown };

    return typeof detail === 'string' && detail !== '' ? detail : null;
  } catch {
    return null;
  }
}

/** Whether a call failed because the session has ended. */
function isSignedOut(error: unknown): boolean {
  return error instanceof RequestApiError && error.status === 401;
}

/** Sends the page back to the sign-in when any call says the session has ended. */
export function onApiError(queryClient: QueryClient, error: unknown): void {
  if (isSignedOut(error)) {
    queryClient.setQueryData(ME_KEY, null);
  }
}

/** The signed-in requester, or `null` when there is no session. */
export function useMe(enabled = true): UseQueryResult<Me | null, Error> {
  const { call, keys } = use(RequestApiContext);

  return useQuery({
    queryKey: [...keys, ...ME_KEY],
    enabled,
    queryFn: async (): Promise<Me | null> => {
      try {
        return await call<Me>('me');
      } catch (error) {
        if (isSignedOut(error)) {
          return null;
        }

        throw error;
      }
    },
  });
}

/** Asks plex.tv for a sign-in and goes there; Plex sends the browser back to this page. */
export function useStartSignIn(): UseMutationResult<void, Error, void> {
  const { call } = use(RequestApiContext);

  return useMutation({
    mutationFn: async (): Promise<void> => {
      const { authUrl } = await call<{ authUrl: string }>('signin', 'POST');
      window.location.assign(authUrl);
    },
  });
}

/** How often a sign-in that waits for plex.tv is checked, in milliseconds. */
export const SIGN_IN_POLL_MS = 3000;

/** Whether the sign-in this browser started has gone through. Polls only while there is one waiting. */
export function useSignInCheck(): UseQueryResult<SignInStatus, Error> {
  const queryClient = useQueryClient();
  const { call } = use(RequestApiContext);

  return useQuery({
    queryKey: ['signin'],
    gcTime: 0,
    queryFn: async (): Promise<SignInStatus> => {
      const { status } = await call<{ status: SignInStatus }>('signin/check', 'POST');

      if (status === 'signedIn') {
        await queryClient.invalidateQueries({ queryKey: ME_KEY });
      }

      return status;
    },
    refetchInterval: (query) => (query.state.data === 'pending' ? SIGN_IN_POLL_MS : false),
  });
}

/** Ends the session and forgets everything the page had read. */
export function useSignOut(): UseMutationResult<void, Error, void> {
  const queryClient = useQueryClient();
  const { call } = use(RequestApiContext);

  return useMutation({
    mutationFn: () => call<void>('signout', 'POST'),
    onSuccess: () => {
      queryClient.removeQueries({ predicate: (query) => query.queryKey[0] !== ME_KEY[0] });
      queryClient.setQueryData(ME_KEY, null);
    },
  });
}

/** One search. It is not repeated on its own: searches are limited, and a request updates its row here. */
export function useSearch(kind: RequestKind, term: string): UseQueryResult<SearchResult[], Error> {
  const { call, keys } = use(RequestApiContext);

  return useQuery({
    queryKey: [...keys, 'search', kind, term],
    enabled: term !== '',
    staleTime: Infinity,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    queryFn: () => call<SearchResult[]>(`search?${new URLSearchParams({ kind, term }).toString()}`),
  });
}

/** The requester's own requests. Songs arrive while the page is open, so the list is read again now and then. */
export function useOwnRequests(): UseQueryResult<OwnRequest[], Error> {
  const { call, keys } = use(RequestApiContext);

  return useQuery({
    queryKey: [...keys, ...REQUESTS_KEY],
    refetchInterval: 30_000,
    queryFn: () => call<OwnRequest[]>('requests'),
  });
}

/** Asks for one search result, and shows what became of it in every search that lists it. */
export function useCreateRequest(): UseMutationResult<{ status: RequestStatus }, Error, SearchResult> {
  const queryClient = useQueryClient();
  const { call, keys } = use(RequestApiContext);

  return useMutation({
    mutationFn: ({ kind, source, id }: SearchResult) =>
      call<{ status: RequestStatus }>('requests', 'POST', { kind, source, id }),
    onSuccess: ({ status }, asked) => {
      queryClient.setQueriesData<SearchResult[]>({ queryKey: [...keys, 'search'] }, (results) =>
        results?.map((result) =>
          result.kind === asked.kind && result.source === asked.source && result.id === asked.id
            ? { ...result, status }
            : result,
        ),
      );
    },
    onSettled: () =>
      Promise.all([invalidate(queryClient, [...keys, ...ME_KEY]), invalidate(queryClient, [...keys, ...REQUESTS_KEY])]),
  });
}

/** Takes back a request that still waits. */
export function useCancelRequest(): UseMutationResult<void, Error, number> {
  const queryClient = useQueryClient();
  const { call, keys } = use(RequestApiContext);

  return useMutation({
    mutationFn: async (id: number): Promise<void> => {
      try {
        await call<void>(`requests/${String(id)}`, 'DELETE');
      } catch (error) {
        // Settled meanwhile: the list below shows what it became.
        if (!(error instanceof RequestApiError && error.status === 404)) {
          throw error;
        }
      }
    },
    onSettled: () => {
      // The searches show "Requested" for it; they are read again when they are next on screen.
      queryClient.removeQueries({ queryKey: [...keys, 'search'], type: 'inactive' });

      return Promise.all([
        invalidate(queryClient, [...keys, ...ME_KEY]),
        invalidate(queryClient, [...keys, ...REQUESTS_KEY]),
      ]);
    },
  });
}

function invalidate(queryClient: QueryClient, queryKey: readonly string[]): Promise<void> {
  return queryClient.invalidateQueries({ queryKey });
}

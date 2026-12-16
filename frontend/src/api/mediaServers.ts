import {
  useMutation,
  useQuery,
  useQueryClient,
  type UseMutationResult,
  type UseQueryResult,
} from '@tanstack/react-query';
import { useApiClient } from './context';
import { ApiError } from './errors';
import { validationFields, ValidationError } from './profiles';
import type { components } from './schema';

/**
 * The Jellyfin, Navidrome and autopulse connections. A secret never comes back: the API sends {@link SECRET_MASK}
 * in its place, and sending the mask back keeps the stored one.
 */

export type MediaServerStateResource = components['schemas']['MediaServerStateResource'];
export type JellyfinResource = components['schemas']['JellyfinResource'];
export type NavidromeResource = components['schemas']['NavidromeResource'];
export type AutopulseResource = components['schemas']['AutopulseResource'];
export type JellyfinUpdateResource = components['schemas']['JellyfinUpdateResource'];
export type NavidromeUpdateResource = components['schemas']['NavidromeUpdateResource'];
export type AutopulseUpdateResource = components['schemas']['AutopulseUpdateResource'];
export type LibraryPathResource = components['schemas']['LibraryPathResource'];
export type MediaServerTestResource = components['schemas']['MediaServerTestResource'];
export type UnmatchedLibraryResource = components['schemas']['UnmatchedLibraryResource'];

export const MEDIA_SERVERS_QUERY_KEY = ['mediaserver'] as const;

/** Reads a problem member the API may have left out. */
function problemText(body: unknown, member: 'detail' | 'title'): string | null {
  if (typeof body !== 'object' || body === null) {
    return null;
  }

  const value = (body as Record<string, unknown>)[member];

  return typeof value === 'string' && value !== '' ? value : null;
}

/** The error a failed call throws: a `ValidationError` when the API named the fields it refused. */
function mediaServerProblem(status: number, body: unknown, fallback: string): ApiError {
  const fields = validationFields(body);
  const first = Object.values(fields)[0];

  if (first !== undefined) {
    return new ValidationError(status, first, fields);
  }

  return new ApiError(status, problemText(body, 'detail') ?? problemText(body, 'title') ?? fallback);
}

/** The field messages a failed call carried, keyed by the request member the API named. */
export function fieldErrors(error: Error | null): Record<string, string> {
  return error instanceof ValidationError ? error.fields : {};
}

/** All the connections. */
export function useMediaServers(): UseQueryResult<MediaServerStateResource, Error> {
  const client = useApiClient();

  return useQuery({
    queryKey: MEDIA_SERVERS_QUERY_KEY,
    queryFn: async (): Promise<MediaServerStateResource> => {
      const { data, error, response } = await client.GET('/api/v1/mediaserver');

      if (!response.ok || data === undefined) {
        throw mediaServerProblem(response.status, error, 'The media servers could not be read.');
      }

      return data;
    },
  });
}

/** Replaces one server's part of the cached state, so the page shows the write at once. */
function useStore() {
  const queryClient = useQueryClient();

  return (patch: Partial<MediaServerStateResource>) => {
    const current = queryClient.getQueryData<MediaServerStateResource>(MEDIA_SERVERS_QUERY_KEY);

    if (current === undefined) {
      void queryClient.invalidateQueries({ queryKey: MEDIA_SERVERS_QUERY_KEY });

      return;
    }

    queryClient.setQueryData(MEDIA_SERVERS_QUERY_KEY, { ...current, ...patch });
  };
}

/** Saves the Jellyfin connection. */
export function useSaveJellyfin(): UseMutationResult<JellyfinResource, Error, JellyfinUpdateResource> {
  const client = useApiClient();
  const store = useStore();

  return useMutation({
    mutationFn: async (body: JellyfinUpdateResource): Promise<JellyfinResource> => {
      const { data, error, response } = await client.PUT('/api/v1/mediaserver/jellyfin', { body });

      if (!response.ok || data === undefined) {
        throw mediaServerProblem(response.status, error, 'The Jellyfin connection could not be saved.');
      }

      return data;
    },
    onSuccess: (jellyfin) => store({ jellyfin }),
  });
}

/** Saves the Navidrome connection. */
export function useSaveNavidrome(): UseMutationResult<NavidromeResource, Error, NavidromeUpdateResource> {
  const client = useApiClient();
  const store = useStore();

  return useMutation({
    mutationFn: async (body: NavidromeUpdateResource): Promise<NavidromeResource> => {
      const { data, error, response } = await client.PUT('/api/v1/mediaserver/navidrome', { body });

      if (!response.ok || data === undefined) {
        throw mediaServerProblem(response.status, error, 'The Navidrome connection could not be saved.');
      }

      return data;
    },
    onSuccess: (navidrome) => store({ navidrome }),
  });
}

/** Forgets the Jellyfin connection. */
export function useDisconnectJellyfin(): UseMutationResult<void, Error, void> {
  const client = useApiClient();
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: async (): Promise<void> => {
      const { error, response } = await client.DELETE('/api/v1/mediaserver/jellyfin');

      if (!response.ok) {
        throw mediaServerProblem(response.status, error, 'Jellyfin could not be disconnected.');
      }
    },
    onSuccess: () => queryClient.invalidateQueries({ queryKey: MEDIA_SERVERS_QUERY_KEY }),
  });
}

/** Forgets the Navidrome connection. */
export function useDisconnectNavidrome(): UseMutationResult<void, Error, void> {
  const client = useApiClient();
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: async (): Promise<void> => {
      const { error, response } = await client.DELETE('/api/v1/mediaserver/navidrome');

      if (!response.ok) {
        throw mediaServerProblem(response.status, error, 'Navidrome could not be disconnected.');
      }
    },
    onSuccess: () => queryClient.invalidateQueries({ queryKey: MEDIA_SERVERS_QUERY_KEY }),
  });
}

/** Tests the Jellyfin connection the form describes, saved or not. A failure arrives as `ok: false`. */
export function useTestJellyfin(): UseMutationResult<MediaServerTestResource, Error, JellyfinUpdateResource> {
  const client = useApiClient();

  return useMutation({
    mutationFn: async (body: JellyfinUpdateResource): Promise<MediaServerTestResource> => {
      const { data, error, response } = await client.POST('/api/v1/mediaserver/jellyfin/test', { body });

      if (!response.ok || data === undefined) {
        throw mediaServerProblem(response.status, error, 'Jellyfin could not be tested.');
      }

      return data;
    },
  });
}

/** Tests the Navidrome connection the form describes, saved or not. A failure arrives as `ok: false`. */
export function useTestNavidrome(): UseMutationResult<MediaServerTestResource, Error, NavidromeUpdateResource> {
  const client = useApiClient();

  return useMutation({
    mutationFn: async (body: NavidromeUpdateResource): Promise<MediaServerTestResource> => {
      const { data, error, response } = await client.POST('/api/v1/mediaserver/navidrome/test', { body });

      if (!response.ok || data === undefined) {
        throw mediaServerProblem(response.status, error, 'Navidrome could not be tested.');
      }

      return data;
    },
  });
}

/** Saves the autopulse connection. */
export function useSaveAutopulse(): UseMutationResult<AutopulseResource, Error, AutopulseUpdateResource> {
  const client = useApiClient();
  const store = useStore();

  return useMutation({
    mutationFn: async (body: AutopulseUpdateResource): Promise<AutopulseResource> => {
      const { data, error, response } = await client.PUT('/api/v1/mediaserver/autopulse', { body });

      if (!response.ok || data === undefined) {
        throw mediaServerProblem(response.status, error, 'The autopulse connection could not be saved.');
      }

      return data;
    },
    onSuccess: (autopulse) => store({ autopulse }),
  });
}

/** Forgets the autopulse connection. */
export function useDisconnectAutopulse(): UseMutationResult<void, Error, void> {
  const client = useApiClient();
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: async (): Promise<void> => {
      const { error, response } = await client.DELETE('/api/v1/mediaserver/autopulse');

      if (!response.ok) {
        throw mediaServerProblem(response.status, error, 'autopulse could not be disconnected.');
      }
    },
    onSuccess: () => queryClient.invalidateQueries({ queryKey: MEDIA_SERVERS_QUERY_KEY }),
  });
}

/** Tests the autopulse connection the form describes, saved or not. A failure arrives as `ok: false`. */
export function useTestAutopulse(): UseMutationResult<MediaServerTestResource, Error, AutopulseUpdateResource> {
  const client = useApiClient();

  return useMutation({
    mutationFn: async (body: AutopulseUpdateResource): Promise<MediaServerTestResource> => {
      const { data, error, response } = await client.POST('/api/v1/mediaserver/autopulse/test', { body });

      if (!response.ok || data === undefined) {
        throw mediaServerProblem(response.status, error, 'autopulse could not be tested.');
      }

      return data;
    },
  });
}

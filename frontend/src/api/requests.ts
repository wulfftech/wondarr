import {
  useMutation,
  useQuery,
  useQueryClient,
  type UseMutationResult,
  type UseQueryResult,
} from '@tanstack/react-query';
import { useApiClient } from './context';
import { ApiError } from './errors';
import { pagingValues, type Paging } from './paging';
import type { components } from './schema';
import { problemError } from './songs';

/** The owner's side of the request page (ADR-0015): the requests, the people and the settings. */

export type MusicRequestResource = components['schemas']['MusicRequestResource'];
export type MusicRequestPage = components['schemas']['PagingResourceOfMusicRequestResource'];
// from the contract, replace with schema.d.ts
export type MusicRequestStatusResource = components['schemas']['MusicRequestStatusResource'] & {
  usersMayRequest: boolean;
};
// from the contract, replace with schema.d.ts
export type RequesterResource = components['schemas']['RequesterResource'] & { provider: string };
export type RequesterInputResource = components['schemas']['RequesterInputResource'];
// from the contract, replace with schema.d.ts
export type RequestSettingsResource = components['schemas']['RequestSettingsResource'] & { usersMayRequest: boolean };

/** Everything below hangs off this key, so one `request` push refreshes the list, the badge and the counts. */
export const REQUESTS_QUERY_KEY = ['requests'] as const;

const REQUESTERS_KEY = [...REQUESTS_QUERY_KEY, 'requesters'] as const;

/** Whether the request page is on, and how many requests wait. */
export function useRequestStatus(enabled = true): UseQueryResult<MusicRequestStatusResource, Error> {
  const client = useApiClient();

  return useQuery({
    queryKey: [...REQUESTS_QUERY_KEY, 'status'],
    enabled,
    queryFn: async (): Promise<MusicRequestStatusResource> => {
      const { data, response } = await client.GET('/api/v1/request/status');

      if (!response.ok || data === undefined) {
        throw new ApiError(response.status, 'The request status could not be read.');
      }

      return data as MusicRequestStatusResource;
    },
  });
}

/** One page of the waiting requests, or of the settled ones. */
export function useMusicRequests(paging: Paging, pending: boolean): UseQueryResult<MusicRequestPage, Error> {
  const client = useApiClient();

  return useQuery({
    queryKey: [...REQUESTS_QUERY_KEY, 'list', paging, pending],
    queryFn: async (): Promise<MusicRequestPage> => {
      const { data, response } = await client.GET('/api/v1/request', {
        // The document leaves the paging values out; see `paging.ts`.
        params: { query: { ...pagingValues(paging), pending } as never },
      });

      if (!response.ok || data === undefined) {
        throw new ApiError(response.status, 'The requests could not be read.');
      }

      return data;
    },
  });
}

/** Approves or declines one request, and everyone else's waiting request for the same thing. */
export function useSettleRequest(): UseMutationResult<void, Error, { id: number; approve: boolean }> {
  const client = useApiClient();
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: async ({ id, approve }: { id: number; approve: boolean }): Promise<void> => {
      const params = { params: { path: { id } } };
      const { response } = approve
        ? await client.POST('/api/v1/request/{id}/approve', params)
        : await client.POST('/api/v1/request/{id}/decline', params);

      // 404: it was cancelled or settled in another tab, and the refetch below takes the row away.
      if (!response.ok && response.status !== 404) {
        throw new ApiError(response.status, 'The request could not be saved. Try again.');
      }
    },
    onSettled: () => queryClient.invalidateQueries({ queryKey: REQUESTS_QUERY_KEY }),
  });
}

/** Everyone who has signed in to the request page. */
export function useRequesters(): UseQueryResult<RequesterResource[], Error> {
  const client = useApiClient();

  return useQuery({
    queryKey: REQUESTERS_KEY,
    queryFn: async (): Promise<RequesterResource[]> => {
      const { data, response } = await client.GET('/api/v1/requester');

      if (!response.ok || !Array.isArray(data)) {
        throw new ApiError(response.status, 'The requesters could not be read.');
      }

      return data as RequesterResource[];
    },
  });
}

/** Changes one requester's approval, limit or access; only the change is sent. */
export function useUpdateRequester(): UseMutationResult<
  RequesterResource,
  Error,
  { id: number; change: Partial<RequesterInputResource> }
> {
  const client = useApiClient();
  const queryClient = useQueryClient();

  return useMutation({
    // One after the other, so two quick changes of the same field end on the later one.
    scope: { id: 'requester' },
    // Shown at once; the list is read again when the save is over, which also undoes one that failed.
    onMutate: ({ id, change }) => {
      queryClient.setQueryData<RequesterResource[]>(REQUESTERS_KEY, (rows) =>
        rows?.map((row) => (Number(row.id) === id ? ({ ...row, ...change } as RequesterResource) : row)),
      );
    },
    mutationFn: async ({ id, change }): Promise<RequesterResource> => {
      const { data, error, response } = await client.PUT('/api/v1/requester/{id}', {
        params: { path: { id } },
        body: change,
      });

      if (!response.ok || data === undefined) {
        throw problemError(response.status, error, 'The requester could not be saved. Try again.');
      }

      return data as RequesterResource;
    },
    onSettled: () => queryClient.invalidateQueries({ queryKey: REQUESTERS_KEY }),
  });
}

/** The request page's settings. */
export function useRequestSettings(): UseQueryResult<RequestSettingsResource, Error> {
  const client = useApiClient();

  return useQuery({
    queryKey: [...REQUESTS_QUERY_KEY, 'settings'],
    queryFn: async (): Promise<RequestSettingsResource> => {
      const { data, response } = await client.GET('/api/v1/request/settings');

      if (!response.ok || data === undefined) {
        throw new ApiError(response.status, 'The request settings could not be read.');
      }

      return data as RequestSettingsResource;
    },
  });
}

/** Saves the request page's settings. */
export function useSaveRequestSettings(): UseMutationResult<RequestSettingsResource, Error, RequestSettingsResource> {
  const client = useApiClient();
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: async (body: RequestSettingsResource): Promise<RequestSettingsResource> => {
      const { data, error, response } = await client.PUT('/api/v1/request/settings', { body });

      if (!response.ok || data === undefined) {
        throw problemError(response.status, error, 'The request settings could not be saved. Try again.');
      }

      return data as RequestSettingsResource;
    },
    onSuccess: () => queryClient.invalidateQueries({ queryKey: REQUESTS_QUERY_KEY }),
  });
}

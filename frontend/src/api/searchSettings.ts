import {
  useMutation,
  useQuery,
  useQueryClient,
  type UseMutationResult,
  type UseQueryResult,
} from '@tanstack/react-query';
import { useApiClient } from './context';
import { ApiError } from './errors';
import type { components } from './schema';
import { firstMessage } from './update';

/**
 * The search setting on Settings → Indexers: whether torrents and usenet are asked before YouTube
 * (`search.torrents_before_youtube` in `config.yml`).
 */

export type SearchSettings = components['schemas']['SearchSettingsResource'];

export const SEARCH_SETTINGS_QUERY_KEY = ['search-settings'] as const;

/** Where torrents and usenet come in the order, and whether the environment owns the setting. */
export function useSearchSettings(): UseQueryResult<SearchSettings, Error> {
  const client = useApiClient();

  return useQuery({
    queryKey: SEARCH_SETTINGS_QUERY_KEY,
    queryFn: async (): Promise<SearchSettings> => {
      const { data, response } = await client.GET('/api/v1/config/search');

      if (!response.ok || data === undefined) {
        throw new ApiError(response.status, 'The search settings request failed.');
      }

      return data;
    },
  });
}

/** Switches the source order. */
export function useSaveSearchSettings(): UseMutationResult<SearchSettings, Error, boolean> {
  const client = useApiClient();
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: async (torrentsBeforeYouTube: boolean): Promise<SearchSettings> => {
      const { data, error, response } = await client.PUT('/api/v1/config/search', {
        body: { torrentsBeforeYouTube },
      });

      if (!response.ok || data === undefined) {
        throw new ApiError(response.status, firstMessage(error) ?? 'The setting could not be saved.');
      }

      return data;
    },
    onSuccess: (settings) => {
      queryClient.setQueryData(SEARCH_SETTINGS_QUERY_KEY, settings);
    },
  });
}

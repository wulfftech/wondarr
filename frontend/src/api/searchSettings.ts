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
 * The search settings on Settings → Indexers: whether torrents and usenet are asked before YouTube
 * (`search.torrents_before_youtube` in `config.yml`) and whether the best quality wins over the highest
 * score (`search.best_quality_first`).
 */

export type SearchSettings = components['schemas']['SearchSettingsResource'];
export type SearchSettingsUpdate = components['schemas']['SearchSettingsUpdateResource'];

export const SEARCH_SETTINGS_QUERY_KEY = ['search-settings'] as const;

/** The search settings, and which of them the environment owns. */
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

/** Changes the search settings; a field that is not given keeps its value. */
export function useSaveSearchSettings(): UseMutationResult<SearchSettings, Error, SearchSettingsUpdate> {
  const client = useApiClient();
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: async (body: SearchSettingsUpdate): Promise<SearchSettings> => {
      const { data, error, response } = await client.PUT('/api/v1/config/search', { body });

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

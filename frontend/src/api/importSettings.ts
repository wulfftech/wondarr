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
 * The import settings on Settings → Download clients: whether Wondarr removes what a download left behind
 * after an import (`import.clean_leftover_folders` in `config.yml`), and whether it removes finished torrents
 * it added (`import.remove_finished_torrents`).
 */

export type ImportSettings = components['schemas']['ImportSettingsResource'];

/** A change; a field that is left out stays as it is. */
export type ImportSettingsUpdate = components['schemas']['ImportSettingsUpdateResource'];

export const IMPORT_SETTINGS_QUERY_KEY = ['import-settings'] as const;

/** The import settings, and whether the environment owns them. */
export function useImportSettings(): UseQueryResult<ImportSettings, Error> {
  const client = useApiClient();

  return useQuery({
    queryKey: IMPORT_SETTINGS_QUERY_KEY,
    queryFn: async (): Promise<ImportSettings> => {
      const { data, response } = await client.GET('/api/v1/config/import');

      if (!response.ok || data === undefined) {
        throw new ApiError(response.status, 'The import settings request failed.');
      }

      return data;
    },
  });
}

/** A refused write: the server names the environment variable that owns the setting. */
export class ImportSettingsError extends ApiError {
  constructor(status: number, message: string) {
    super(status, message);
    this.name = 'ImportSettingsError';
  }
}

/** Changes the import settings. */
export function useSaveImportSettings(): UseMutationResult<ImportSettings, Error, ImportSettingsUpdate> {
  const client = useApiClient();
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: async (update: ImportSettingsUpdate): Promise<ImportSettings> => {
      const { data, error, response } = await client.PUT('/api/v1/config/import', {
        body: update,
      });

      if (!response.ok || data === undefined) {
        throw new ImportSettingsError(response.status, firstMessage(error) ?? 'The setting could not be saved.');
      }

      return data;
    },
    onSuccess: (settings) => {
      queryClient.setQueryData(IMPORT_SETTINGS_QUERY_KEY, settings);
    },
  });
}

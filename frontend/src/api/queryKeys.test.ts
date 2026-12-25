import { QueryClient } from '@tanstack/react-query';
import { describe, expect, it } from 'vitest';
import { DOWNLOAD_CLIENT_SCHEMA_QUERY_KEY, DOWNLOAD_CLIENTS_QUERY_KEY } from './downloadClients';
import { IMPORT_LIST_SCHEMA_QUERY_KEY, IMPORT_LISTS_QUERY_KEY } from './importLists';
import { INDEXER_SCHEMA_QUERY_KEY, INDEXERS_QUERY_KEY } from './indexers';
import { NOTIFICATION_SCHEMA_QUERY_KEY, NOTIFICATIONS_QUERY_KEY } from './notifications';
import { ARTISTS_QUERY_KEY, invalidateLibrary } from './songs';

/** Whether invalidating `list` would also refetch the query under `other`. */
async function reaches(list: readonly string[], other: readonly string[]): Promise<boolean> {
  const queryClient = new QueryClient();
  queryClient.setQueryData(other, []);

  await queryClient.invalidateQueries({ queryKey: list });

  return queryClient.getQueryState(other)?.isInvalidated === true;
}

describe('query keys', () => {
  it.each([
    ['import list', IMPORT_LISTS_QUERY_KEY, IMPORT_LIST_SCHEMA_QUERY_KEY],
    ['indexer', INDEXERS_QUERY_KEY, INDEXER_SCHEMA_QUERY_KEY],
    ['download client', DOWNLOAD_CLIENTS_QUERY_KEY, DOWNLOAD_CLIENT_SCHEMA_QUERY_KEY],
    ['notification', NOTIFICATIONS_QUERY_KEY, NOTIFICATION_SCHEMA_QUERY_KEY],
  ])('leaves the %s schema alone when the list changes', async (_name, list, schema) => {
    expect(await reaches(list, schema)).toBe(false);
  });

  it('refreshes the artists with the rest of the library', () => {
    const queryClient = new QueryClient();
    queryClient.setQueryData(ARTISTS_QUERY_KEY, []);

    invalidateLibrary(queryClient);

    expect(queryClient.getQueryState(ARTISTS_QUERY_KEY)?.isInvalidated).toBe(true);
  });
});

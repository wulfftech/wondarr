import { QueryClient } from '@tanstack/react-query';
import { describe, expect, it } from 'vitest';
import { ARTISTS_QUERY_KEY, invalidateLibrary } from './songs';

describe('query keys', () => {
  it('refreshes the artists with the rest of the library', () => {
    const queryClient = new QueryClient();
    queryClient.setQueryData(ARTISTS_QUERY_KEY, []);

    invalidateLibrary(queryClient);

    expect(queryClient.getQueryState(ARTISTS_QUERY_KEY)?.isInvalidated).toBe(true);
  });
});

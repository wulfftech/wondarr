import { QueryClient } from '@tanstack/react-query';
import { describe, expect, it } from 'vitest';
import { firstPage } from './paging';
import { ARTIST_POSTERS_QUERY_KEY } from './artistPosters';
import { invalidateLibrary, SONGS_QUERY_KEY } from './songs';

describe('the poster query', () => {
  const key = [...ARTIST_POSTERS_QUERY_KEY, firstPage(24), {}];

  it('is refreshed wherever the library is refreshed', () => {
    const queryClient = new QueryClient();

    queryClient.setQueryData(key, { records: [] });
    invalidateLibrary(queryClient);

    expect(queryClient.getQueryState(key)?.isInvalidated).toBe(true);
  });

  it('is refreshed wherever the song list is refreshed by its own key', () => {
    // The SignalR handler, Compact, the music video actions and the library conversion invalidate this key.
    const queryClient = new QueryClient();

    queryClient.setQueryData(key, { records: [] });
    void queryClient.invalidateQueries({ queryKey: SONGS_QUERY_KEY });

    expect(queryClient.getQueryState(key)?.isInvalidated).toBe(true);
  });
});

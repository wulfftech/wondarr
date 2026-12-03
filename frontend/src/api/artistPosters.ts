import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiOrigin } from './client';
import { useApiClient } from './context';
import type { AppConfig } from './bootstrap';
import { ApiError } from './errors';
import { pagingValues, type Paging } from './paging';
import type { components } from './schema';
import { listQuery, SONGS_QUERY_KEY, songFilterValues, type SongFilters } from './songs';

/** The Library page's poster view: one card per artist, and the picture on it. */

export type ArtistPosterResource = components['schemas']['ArtistPosterResource'];
export type ArtistPosterPage = components['schemas']['PagingResourceOfArtistPosterResource'];

/**
 * Under the songs' key on purpose: the posters count the same songs, so everything that refreshes the song list
 * (`invalidateLibrary`, the SignalR handler, Compact, music videos, conversions) refreshes them too.
 */
export const ARTIST_POSTERS_QUERY_KEY = [...SONGS_QUERY_KEY, 'artist-posters'] as const;

/**
 * The artists who are the primary artist of a song the filters match, by sort name. The filters are the
 * song list's, and each card's counts are those of the matching songs the artist is credited on, which is what
 * the song list shows once the artist filter is set.
 */
export function useArtistPosters(
  paging: Paging,
  filters: SongFilters,
  enabled = true,
): UseQueryResult<ArtistPosterPage, Error> {
  const client = useApiClient();

  return useQuery({
    queryKey: [...ARTIST_POSTERS_QUERY_KEY, paging, filters],
    enabled,
    queryFn: async (): Promise<ArtistPosterPage> => {
      const query = { ...pagingValues(paging), ...songFilterValues(filters) };
      const { data, response } = await client.GET('/api/v1/artist/poster', {
        params: { query: listQuery(query) },
      });

      if (!response.ok || data === undefined) {
        throw new ApiError(response.status, 'The artist posters request failed.');
      }

      return data;
    },
  });
}

/**
 * Where an artist's picture is served. It is a plain URL for an `<img>`, built from the page's origin and URL
 * base like the music video thumbnails; the browser sends the session along with the image request.
 */
export function artistImageUrl(config: AppConfig, artistId: number | string, preferLocal: boolean): string {
  return `${apiOrigin(config)}/api/v1/artist/${String(artistId)}/image?preferLocal=${preferLocal ? 'true' : 'false'}`;
}

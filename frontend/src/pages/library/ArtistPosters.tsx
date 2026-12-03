import { Card, Center, Image, Pagination, SimpleGrid, Stack, Text, UnstyledButton } from '@mantine/core';
import { UserRound } from 'lucide-react';
import { useState } from 'react';
import { artistImageUrl, type ArtistPosterResource } from '../../api/artistPosters';
import { useAppConfig } from '../../api/context';
import type { Paging } from '../../api/paging';
import { EmptyState, ErrorState, LoadingState } from '../../components/DataState';

/** The Library page's poster view: a paged grid with one card per artist. */

/** How many cards a page holds. */
export const POSTERS_PAGE_SIZE = 24;

/** Album covers and artist photos are square. */
const SQUARE = { aspectRatio: '1' };

/** "1 song", "3 songs". */
function songs(count: number): string {
  return `${String(count)} ${count === 1 ? 'song' : 'songs'}`;
}

/** The artist's picture, or a placeholder while there is none (or it failed to load). */
function PosterImage({ artist, preferLocal }: { artist: ArtistPosterResource; preferLocal: boolean }) {
  const config = useAppConfig();
  const [failed, setFailed] = useState(false);

  if (failed) {
    return (
      <Center
        style={SQUARE}
        bg="var(--mantine-color-default-hover)"
        aria-hidden="true"
        data-testid="poster-placeholder"
      >
        <UserRound size={48} opacity={0.5} />
      </Center>
    );
  }

  return (
    <Image
      src={artistImageUrl(config, artist.id, preferLocal)}
      alt=""
      style={SQUARE}
      fit="cover"
      loading="lazy"
      onError={() => setFailed(true)}
    />
  );
}

/** One artist: the picture, the name and how many of their songs are there and missing. */
function PosterCard({
  artist,
  preferLocal,
  onOpen,
}: {
  artist: ArtistPosterResource;
  preferLocal: boolean;
  onOpen: (artistId: number, name: string) => void;
}) {
  const total = Number(artist.songCount);
  const missing = Number(artist.missingCount);
  const have = total - missing;

  return (
    <UnstyledButton
      type="button"
      aria-label={`${artist.name}, ${songs(total)}, ${String(missing)} missing`}
      onClick={() => onOpen(Number(artist.id), artist.name)}
    >
      <Card withBorder padding="xs" h="100%">
        <Card.Section>
          {/* A failed picture is a state of its own: asking for the other picture order starts over. */}
          <PosterImage key={String(preferLocal)} artist={artist} preferLocal={preferLocal} />
        </Card.Section>
        <Stack gap={2} mt="xs">
          <Text fw={600} size="sm" lineClamp={2}>
            {artist.name}
          </Text>
          <Text size="xs">{songs(total)}</Text>
          <Text size="xs" c="dimmed">
            {String(have)} there, {String(missing)} missing
          </Text>
        </Stack>
      </Card>
    </UnstyledButton>
  );
}

interface ArtistPostersProps {
  artists: ArtistPosterResource[];
  totalRecords: number;
  paging: Paging;
  onPaging: (paging: Paging) => void;
  isLoading: boolean;
  error: Error | null;
  preferLocal: boolean;
  /** A card was chosen: show this artist's songs. */
  onOpen: (artistId: number, name: string) => void;
}

/** The grid, paged, with the loading, empty and error states. */
export function ArtistPosters({
  artists,
  totalRecords,
  paging,
  onPaging,
  isLoading,
  error,
  preferLocal,
  onOpen,
}: ArtistPostersProps) {
  if (isLoading) {
    return <LoadingState />;
  }

  if (error !== null) {
    return <ErrorState message={error.message} />;
  }

  if (artists.length === 0) {
    return <EmptyState message="No artists in the library match these filters." />;
  }

  const pageCount = Math.max(1, Math.ceil(totalRecords / Math.max(1, paging.pageSize)));

  return (
    <Stack gap="md">
      <SimpleGrid cols={{ base: 2, xs: 3, sm: 4, md: 5, lg: 6 }} spacing="md">
        {artists.map((artist) => (
          <PosterCard key={artist.id} artist={artist} preferLocal={preferLocal} onOpen={onOpen} />
        ))}
      </SimpleGrid>

      {pageCount > 1 && (
        <Center>
          <Pagination total={pageCount} value={paging.page} onChange={(page) => onPaging({ ...paging, page })} />
        </Center>
      )}
    </Stack>
  );
}

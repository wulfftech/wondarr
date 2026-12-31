import { Anchor, Badge, Button, Card, Flex, Group, Select, Stack, Switch, Text, Title } from '@mantine/core';
import { ArrowRightLeft, Disc3, FileX, Radio, Search, Trash2, UserSearch, Wand2 } from 'lucide-react';
import { Link } from 'react-router';
import { type LibraryResource, type QualityProfileResource } from '../../api/profiles';
import type { SongDetailsResource, SongResource } from '../../api/songs';
import { PreviewButton } from '../../components/PreviewButton';
import { formatDuration } from '../../components/SongCells';
import { AlbumCover } from '../../components/song/AlbumOptionLabel';
import { initCaps } from '../../components/text';

/** The album line: `Album by Artist`, the track and disc, and the year. */
function albumLine(song: SongResource): string | null {
  const context = song.albumContext;

  if (context === null) {
    return null;
  }

  const parts: string[] = [];

  if (context.kind === 'pseudoSingles') {
    parts.push(`Singles by ${context.albumArtist}`);
  } else {
    parts.push(`${context.albumTitle} by ${context.albumArtist}`);
  }

  if (context.trackNo !== null) {
    parts.push(
      context.totalTracks === null ? `track ${context.trackNo}` : `track ${context.trackNo} of ${context.totalTracks}`,
    );
  }

  if (context.discNo !== null && Number(context.discNo) > 1) {
    parts.push(`disc ${context.discNo}`);
  }

  if (context.date !== null && context.date !== '') {
    parts.push(context.date.slice(0, 4));
  }

  return parts.join(' · ');
}

/** What the header needs from the page; every change goes back through these. */
export interface SongHeaderProps {
  song: SongResource;
  details: SongDetailsResource | undefined;
  profiles: QualityProfileResource[];
  libraries: LibraryResource[];
  /** Whether the file meets the profile's cutoff; `null` when it cannot be told. */
  cutoffMet: boolean | null;
  searchOpen: boolean;
  onMonitored: (monitored: boolean) => void;
  onProfile: (profileId: number) => void;
  onSearch: () => void;
  searching: boolean;
  onToggleInteractive: () => void;
  onChangeAlbum: () => void;
  onConvert: () => void;
  onMove: () => void;
  /** Opens the dialog that takes a wrong file away; the button shows only for a file Wondarr grabbed. */
  onRemoveFile: () => void;
  onDelete: () => void;
  /** Facts and the preview only. */
  readOnly?: boolean;
}

/** The band at the top of the song page: the cover on the left, the song, its status and its actions. */
export function SongHeader({
  song,
  details,
  profiles,
  libraries,
  cutoffMet,
  searchOpen,
  onMonitored,
  onProfile,
  onSearch,
  searching,
  onToggleInteractive,
  onChangeAlbum,
  onConvert,
  onMove,
  onRemoveFile,
  onDelete,
  readOnly = false,
}: SongHeaderProps) {
  const cover = song.albumContext?.coverUrl ?? details?.deezer?.albumCoverUrl ?? null;
  const album = albumLine(song);
  const library = libraries.find((candidate) => String(candidate.id) === String(song.libraryId));
  const profile = profiles.find((candidate) => String(candidate.id) === String(song.qualityProfileId));
  const tags = song.tags ?? [];

  return (
    <Card withBorder padding="md">
      <Flex direction={{ base: 'column', sm: 'row' }} gap="lg" align={{ base: 'stretch', sm: 'flex-start' }}>
        <AlbumCover url={cover} size={160} />

        <Stack gap="sm" style={{ minWidth: 0, flex: 1 }}>
          <Stack gap={2}>
            <Group gap="xs" align="center">
              <Title order={2} style={{ overflowWrap: 'anywhere' }}>
                {song.title}
              </Title>
              {song.versionFlags.map((flag) => (
                <Badge key={flag} variant="light" size="sm" color="grape">
                  {initCaps(flag)}
                </Badge>
              ))}
            </Group>

            <Text size="md">
              <Anchor component={Link} to={`/library?artistId=${song.primaryArtistId}`}>
                {song.artistCredit}
              </Anchor>
            </Text>

            {album !== null && (
              <Text size="sm" c="dimmed">
                {album}
              </Text>
            )}

            <Text size="xs" c="dimmed">
              {formatDuration(song.durationMs)}
            </Text>
          </Stack>

          <Group gap="sm" align="center">
            {readOnly ? (
              <>
                <Badge variant="light" color={song.monitored ? 'blue' : 'gray'} size="lg">
                  {song.monitored ? 'Monitored' : 'Unmonitored'}
                </Badge>
                {profile !== undefined && (
                  <Badge variant="outline" color="gray" size="lg">
                    {profile.name}
                  </Badge>
                )}
              </>
            ) : (
              <>
                <Switch
                  label="Monitored"
                  checked={song.monitored}
                  onChange={(event) => onMonitored(event.currentTarget.checked)}
                />

                <Select
                  aria-label="Quality profile"
                  size="xs"
                  w={190}
                  allowDeselect={false}
                  data={profiles.map((profile) => ({ value: String(profile.id), label: profile.name }))}
                  value={String(song.qualityProfileId)}
                  onChange={(value) => {
                    if (value !== null) {
                      onProfile(Number(value));
                    }
                  }}
                />
              </>
            )}

            {library !== undefined && (
              <Badge variant="outline" color="gray" size="lg">
                {library.name}
              </Badge>
            )}

            <Badge color={song.hasFile ? 'green' : 'red'} variant="light" size="lg">
              {song.hasFile ? 'Downloaded' : 'Missing'}
            </Badge>

            {cutoffMet !== null && (
              <Badge color={cutoffMet ? 'green' : 'orange'} variant="light" size="lg">
                {cutoffMet ? 'Cutoff met' : 'Cutoff not met'}
              </Badge>
            )}
          </Group>

          {tags.length > 0 && (
            <Group gap={6} aria-label="Tags">
              {tags.map((tag) => (
                <Badge key={tag} variant="light" color="teal" size="sm">
                  {tag}
                </Badge>
              ))}
            </Group>
          )}

          <Group gap="xs">
            {!readOnly && (
              <>
                <Button size="xs" leftSection={<Search size={14} />} loading={searching} onClick={onSearch}>
                  Search
                </Button>
                <Button
                  size="xs"
                  variant={searchOpen ? 'filled' : 'light'}
                  leftSection={<UserSearch size={14} />}
                  aria-expanded={searchOpen}
                  onClick={onToggleInteractive}
                >
                  Interactive search
                </Button>
                <Button
                  size="xs"
                  variant="default"
                  leftSection={<Radio size={14} />}
                  component={Link}
                  to={`/discover/${String(song.id)}`}
                >
                  Discover from this
                </Button>
                <Button size="xs" variant="default" leftSection={<Disc3 size={14} />} onClick={onChangeAlbum}>
                  Change album…
                </Button>
                <Button size="xs" variant="default" leftSection={<Wand2 size={14} />} onClick={onConvert}>
                  Convert…
                </Button>
                {libraries.length > 1 && (
                  <Button size="xs" variant="default" leftSection={<ArrowRightLeft size={14} />} onClick={onMove}>
                    Move…
                  </Button>
                )}
                {/* A reference library's file, or a copy adopted from one, is the user's own: Wondarr never removes it. */}
                {song.file !== undefined &&
                  song.file !== null &&
                  song.file.sourceType !== 'reference' &&
                  song.file.sourceType !== 'adopted' && (
                    <Button
                      size="xs"
                      variant="light"
                      color="red"
                      leftSection={<FileX size={14} />}
                      onClick={onRemoveFile}
                    >
                      Remove file…
                    </Button>
                  )}
                <Button size="xs" variant="light" color="red" leftSection={<Trash2 size={14} />} onClick={onDelete}>
                  Delete
                </Button>
              </>
            )}
            <PreviewButton deezerId={null} songId={Number(song.id)} />
          </Group>
        </Stack>
      </Flex>
    </Card>
  );
}

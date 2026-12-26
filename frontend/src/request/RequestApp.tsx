import {
  ActionIcon,
  Alert,
  Badge,
  Button,
  Card,
  Center,
  Container,
  Group,
  Progress,
  SegmentedControl,
  Stack,
  Tabs,
  Text,
  TextInput,
  Title,
  useComputedColorScheme,
  useMantineColorScheme,
} from '@mantine/core';
import { CircleAlert, LogOut, Moon, Sun, X } from 'lucide-react';
import { useState, type ReactNode } from 'react';
import iconUrl from '../../public/icon.svg';
import { formatAge } from '../components/age';
import { EmptyState, LoadingState } from '../components/DataState';
import { RequestStatusBadge } from '../components/RequestStatusBadge';
import { formatDuration } from '../components/SongCells';
import { initCaps } from '../components/text';
import {
  useCancelRequest,
  useCreateRequest,
  useMe,
  useOwnRequests,
  useSearch,
  useSignInCheck,
  useSignOut,
  useStartSignIn,
  type OwnRequest,
  type RequestKind,
  type SearchResult,
} from './api';
import { Cover, PreviewCover } from './Cover';
import classes from './RequestApp.module.css';

/** The request page (ADR-0015): sign in with Plex, search, ask, and see what became of it. */

/** How many songs an artist request takes; `RequestTargetResolver.ArtistSongs` decides. */
const ARTIST_SONGS = 10;

const KIND_LABELS: Record<RequestKind, string> = { song: 'Song', album: 'Album', artist: 'Artist' };

function ErrorAlert({ error }: { error: Error | null }) {
  return error === null ? null : (
    <Alert color="red" icon={<CircleAlert size={16} />} p="xs" role="alert">
      {error.message}
    </Alert>
  );
}

function Dimmed({ children }: { children: ReactNode }) {
  return (
    <Text size="xs" c="dimmed">
      {children}
    </Text>
  );
}

/** The line under the title: a song's length and year, an album's type and year, what an artist request is. */
function detailText(result: SearchResult): string {
  if (result.kind === 'artist') {
    return `${String(ARTIST_SONGS)} most played songs`;
  }

  return [result.kind === 'song' ? formatDuration(result.durationMs) : result.type, result.year]
    .filter((part) => part !== null && part !== '' && part !== '—')
    .join(' · ');
}

function ResultCard({ result }: { result: SearchResult }) {
  const create = useCreateRequest();

  return (
    <Stack gap="xs">
      <ErrorAlert error={create.error} />
      <Card withBorder padding="sm">
        <Group wrap="nowrap" gap="sm">
          {result.kind === 'song' ? <PreviewCover song={result} /> : <Cover url={result.coverUrl} kind={result.kind} />}
          <Stack gap={2} flex={1} miw={0}>
            <Text size="sm" fw={500} style={{ overflowWrap: 'anywhere' }}>
              {result.title}
            </Text>
            {result.artist !== null && <Dimmed>{result.artist}</Dimmed>}
            <Group gap={6}>
              <Dimmed>{detailText(result)}</Dimmed>
              {result.versions.map((version) => (
                <Badge key={version} size="xs" variant="light" color="grape">
                  {initCaps(version)}
                </Badge>
              ))}
            </Group>
          </Stack>
          {result.status === null ? (
            <Button
              px="sm"
              h={44}
              flex="none"
              aria-label={`Request ${result.title}`}
              loading={create.isPending}
              onClick={() => create.mutate(result)}
            >
              Request
            </Button>
          ) : (
            <RequestStatusBadge status={result.status} />
          )}
        </Group>
      </Card>
    </Stack>
  );
}

function SearchTab() {
  const [kind, setKind] = useState<RequestKind>('song');
  const [text, setText] = useState('');
  const [term, setTerm] = useState('');
  const search = useSearch(kind, term);

  return (
    <Stack gap="sm">
      <SegmentedControl
        fullWidth
        size="md"
        aria-label="Search for"
        value={kind}
        onChange={(value) => setKind(value)}
        data={[
          { value: 'song', label: 'Songs' },
          { value: 'album', label: 'Albums' },
          { value: 'artist', label: 'Artists' },
        ]}
      />
      <form
        role="search"
        onSubmit={(event) => {
          event.preventDefault();
          const next = text.trim();

          // The same words again after a failure are another try, not the failure kept.
          if (next === term && search.isError) {
            void search.refetch();
          }

          setTerm(next);
        }}
      >
        <Group gap="xs" wrap="nowrap">
          <TextInput
            type="search"
            size="md"
            flex={1}
            miw={0}
            maxLength={200}
            aria-label="Search"
            placeholder={kind === 'song' ? 'Artist - Title' : kind === 'album' ? 'Artist - Album' : 'Artist'}
            value={text}
            onChange={(event) => setText(event.currentTarget.value)}
          />
          <Button type="submit" size="md" px="md" flex="none" loading={search.isFetching}>
            Search
          </Button>
        </Group>
      </form>

      <ErrorAlert error={search.error} />
      {search.isFetching && <LoadingState label="Searching…" />}
      {!search.isFetching && search.data?.length === 0 && <EmptyState message="No matches" />}
      {!search.isFetching &&
        search.data?.map((result) => (
          <ResultCard key={`${result.kind}:${result.source}:${result.id}`} result={result} />
        ))}
    </Stack>
  );
}

function OwnRequestCard({ request }: { request: OwnRequest }) {
  const cancel = useCancelRequest();

  return (
    <Stack gap="xs">
      <ErrorAlert error={cancel.error} />
      <Card withBorder padding="sm">
        <Group wrap="nowrap" gap="sm">
          <Cover url={request.coverUrl} kind={request.kind} />
          <Stack gap={2} flex={1} miw={0}>
            <Text size="sm" fw={500} style={{ overflowWrap: 'anywhere' }}>
              {request.title}
            </Text>
            {request.artist !== null && <Dimmed>{request.artist}</Dimmed>}
            <Dimmed>
              {KIND_LABELS[request.kind]} · {formatAge(request.createdAt)}
            </Dimmed>
            {request.status === 'searching' && request.total > 1 && (
              <Group gap="xs" wrap="nowrap" mt={4}>
                <Progress
                  flex={1}
                  size="sm"
                  value={(100 * request.have) / request.total}
                  aria-label={`${String(request.have)} of ${String(request.total)}`}
                />
                <Dimmed>
                  {request.have} / {request.total}
                </Dimmed>
              </Group>
            )}
          </Stack>
          <RequestStatusBadge status={request.status} />
          {request.status === 'requested' && (
            <ActionIcon
              variant="subtle"
              color="gray"
              size={44}
              mx={-8}
              aria-label={`Cancel ${request.title}`}
              loading={cancel.isPending}
              onClick={() => cancel.mutate(request.id)}
            >
              <X size={18} />
            </ActionIcon>
          )}
        </Group>
      </Card>
    </Stack>
  );
}

function OwnRequestsTab() {
  const requests = useOwnRequests();

  return (
    <Stack gap="sm">
      <ErrorAlert error={requests.error} />
      {requests.isPending && <LoadingState />}
      {requests.data?.length === 0 && <EmptyState message="No requests" />}
      {requests.data?.map((request) => (
        <OwnRequestCard key={request.id} request={request} />
      ))}
    </Stack>
  );
}

function ColorSchemeToggle() {
  const { setColorScheme } = useMantineColorScheme();
  const isDark = useComputedColorScheme('light') === 'dark';

  return (
    <ActionIcon
      variant="default"
      size={40}
      aria-label="Toggle the colour scheme"
      onClick={() => setColorScheme(isDark ? 'light' : 'dark')}
    >
      {isDark ? <Sun size={16} /> : <Moon size={16} />}
    </ActionIcon>
  );
}

function SignIn() {
  const start = useStartSignIn();
  const check = useSignInCheck();
  const refused = check.data === 'refused' ? new Error('This Plex account has no access') : null;

  return (
    <Center component="main" mih="100dvh" p="md">
      <Stack align="center" gap="xl" w={280}>
        <Stack align="center" gap="sm">
          <img src={iconUrl} alt="" width={72} height={72} />
          <Title order={1} size="h2">
            Wondarr
          </Title>
        </Stack>
        <ErrorAlert error={start.error ?? check.error ?? refused} />
        {/* It stays usable while an earlier sign-in waits: closing plex.tv leaves one waiting for 15 minutes. */}
        <Button fullWidth size="md" loading={start.isPending} onClick={() => start.mutate()}>
          Sign in with Plex
        </Button>
      </Stack>
    </Center>
  );
}

function SongsLeft({ left }: { left: number | null }) {
  return left === null ? null : (
    <Text size="xs" c="dimmed" ta="right" mt="sm">
      {left === 1 ? '1 song' : `${String(left)} songs`} left this week
    </Text>
  );
}

export function RequestApp() {
  const me = useMe();
  const signOut = useSignOut();

  if (me.isPending) {
    return (
      <Center mih="100dvh">
        <LoadingState />
      </Center>
    );
  }

  if (me.data === undefined) {
    return (
      <Container size="xs" p="md">
        <Stack>
          <ErrorAlert error={me.error} />
          <Button variant="default" onClick={() => void me.refetch()}>
            Try again
          </Button>
        </Stack>
      </Container>
    );
  }

  if (me.data === null) {
    return <SignIn />;
  }

  return (
    <div className={classes.requester}>
      <header className={classes.bar}>
        <Container size="xs" px="md" h="100%">
          <Group h="100%" justify="space-between" wrap="nowrap">
            <Group gap="xs">
              <img src={iconUrl} alt="" width={24} height={24} />
              <Text fw={600}>Wondarr</Text>
            </Group>
            <Group gap="xs" wrap="nowrap">
              <ColorSchemeToggle />
              <ActionIcon
                variant="default"
                size={40}
                aria-label="Sign out"
                loading={signOut.isPending}
                onClick={() => signOut.mutate()}
              >
                <LogOut size={16} />
              </ActionIcon>
            </Group>
          </Group>
        </Container>
      </header>

      <Container component="main" size="xs" px="md" pb="xl">
        <ErrorAlert error={signOut.error} />
        <Tabs defaultValue="search">
          <Tabs.List grow className={classes.tabs}>
            <Tabs.Tab value="search" className={classes.tab}>
              Search
            </Tabs.Tab>
            <Tabs.Tab value="requests" className={classes.tab}>
              My requests
            </Tabs.Tab>
          </Tabs.List>
          <SongsLeft left={me.data.songsLeft} />
          <Tabs.Panel value="search" pt="xs">
            <SearchTab />
          </Tabs.Panel>
          <Tabs.Panel value="requests" pt="xs">
            <OwnRequestsTab />
          </Tabs.Panel>
        </Tabs>
      </Container>
    </div>
  );
}

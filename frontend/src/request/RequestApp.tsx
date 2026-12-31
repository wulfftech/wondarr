import {
  ActionIcon,
  Button,
  Center,
  Container,
  Group,
  Stack,
  Text,
  Title,
  useComputedColorScheme,
  useMantineColorScheme,
} from '@mantine/core';
import { LogOut, Moon, Sun } from 'lucide-react';
import iconUrl from '../../public/icon.svg';
import { LoadingState } from '../components/DataState';
import { useMe, useSignInCheck, useSignOut, useStartSignIn } from './api';
import classes from './RequestApp.module.css';
import { ErrorAlert, RequestTabs } from './RequestTabs';

/** The request page (ADR-0015): sign in with Plex, search, ask, and see what became of it. */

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
        <RequestTabs songsLeft={me.data.songsLeft} />
      </Container>
    </div>
  );
}

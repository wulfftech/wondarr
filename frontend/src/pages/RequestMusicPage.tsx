import { Container, Stack, Title } from '@mantine/core';
import { Navigate } from 'react-router';
import { ErrorState, LoadingState } from '../components/DataState';
import { RequestApiError, useMe } from '../request/api';
import { RequestTabs } from '../request/RequestTabs';

/** The request page's search and list, for somebody signed in to Wondarr itself. */
export function RequestMusicPage() {
  const me = useMe();

  if (me.isPending) {
    return <LoadingState />;
  }

  // Switched off (404) or off for this person (403): since the menu was drawn, or typed into the address bar.
  if (me.error instanceof RequestApiError && (me.error.status === 404 || me.error.status === 403)) {
    return <Navigate to="/library" replace />;
  }

  if (me.data === null || me.data === undefined) {
    return <ErrorState message={me.error?.message} />;
  }

  return (
    <Container size="xs" px={0}>
      <Stack gap="md">
        <Title order={2}>Request</Title>
        <RequestTabs songsLeft={me.data.songsLeft} />
      </Stack>
    </Container>
  );
}

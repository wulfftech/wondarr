import { PasswordInput, Stack, TextInput } from '@mantine/core';
import { useState } from 'react';
import {
  fieldErrors,
  useDisconnectNavidrome,
  useMediaServers,
  useSaveNavidrome,
  useTestNavidrome,
  type NavidromeResource,
  type NavidromeUpdateResource,
} from '../../api/mediaServers';
import { SECRET_MASK } from '../../api/notifications';
import { ErrorState, LoadingState } from '../../components/DataState';
import { urlTarget } from '../../components/SchemaFields';
import { MediaServerCard } from './MediaServerCard';

/** The Navidrome form, started from what is stored. */
function NavidromeForm({ stored }: { stored: NavidromeResource }) {
  const save = useSaveNavidrome();
  const test = useTestNavidrome();
  const disconnect = useDisconnectNavidrome();
  const [url, setUrl] = useState(stored.url ?? '');
  const [username, setUsername] = useState(stored.username ?? '');
  const [password, setPassword] = useState('');

  // A stored password is reused only for the address it was saved for: once that differs it is typed again.
  const passwordStored = stored.configured && stored.password !== null;
  const reenter = passwordStored && urlTarget(url) !== urlTarget(stored.url ?? '');

  const body = (): NavidromeUpdateResource => ({
    url: url.trim(),
    username: username.trim(),
    // An empty field keeps the stored password, which is what the mask asks for.
    password: password !== '' ? password : passwordStored && !reenter ? SECRET_MASK : '',
  });

  const errors = { ...fieldErrors(save.error), ...fieldErrors(test.error) };

  return (
    <MediaServerCard
      name="Navidrome"
      configured={stored.configured}
      testing={test.isPending}
      saving={save.isPending}
      disconnecting={disconnect.isPending}
      testResult={test.data}
      testError={test.error}
      saveError={save.error}
      disconnectError={disconnect.error}
      onTest={() => test.mutate(body())}
      onSave={() => save.mutate(body(), { onSuccess: () => setPassword('') })}
      onDisconnect={(done) => disconnect.mutate(undefined, { onSuccess: done })}
    >
      <TextInput
        label="URL"
        placeholder="http://navidrome:4533"
        value={url}
        error={errors.url}
        onChange={(event) => setUrl(event.currentTarget.value)}
      />
      <TextInput
        label="Username"
        value={username}
        error={errors.username}
        onChange={(event) => setUsername(event.currentTarget.value)}
      />
      <PasswordInput
        label={reenter ? 'Password *' : 'Password'}
        description={reenter ? 'Enter it again: the address changed.' : undefined}
        placeholder={passwordStored && !reenter ? SECRET_MASK : undefined}
        value={password}
        error={errors.password}
        onChange={(event) => setPassword(event.currentTarget.value)}
      />
    </MediaServerCard>
  );
}

/** Settings → Navidrome: the address and the account Wondarr scans with. */
export function NavidromeSettingsPage() {
  const state = useMediaServers();

  return (
    <Stack gap="lg">
      {state.isPending && <LoadingState label="Loading the Navidrome connection…" />}

      {state.error !== null && <ErrorState message={state.error.message} />}

      {state.data !== undefined && (
        <NavidromeForm
          key={`${String(state.data.navidrome.configured)}|${state.data.navidrome.url ?? ''}`}
          stored={state.data.navidrome}
        />
      )}
    </Stack>
  );
}

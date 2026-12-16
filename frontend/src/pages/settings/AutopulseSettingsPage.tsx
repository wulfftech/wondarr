import { PasswordInput, Stack, Text, TextInput } from '@mantine/core';
import { useState } from 'react';
import {
  fieldErrors,
  useDisconnectAutopulse,
  useMediaServers,
  useSaveAutopulse,
  useTestAutopulse,
  type AutopulseResource,
  type AutopulseUpdateResource,
} from '../../api/mediaServers';
import { SECRET_MASK } from '../../api/notifications';
import { useLibraries } from '../../api/profiles';
import { ErrorState, LoadingState } from '../../components/DataState';
import { urlTarget } from '../../components/SchemaFields';
import { MediaServerCard } from './MediaServerCard';

type Library = { id: number | string; name: string; rootPath: string };

/** The autopulse form, started from what is stored. */
function AutopulseForm({ stored, libraries }: { stored: AutopulseResource; libraries: Library[] }) {
  const save = useSaveAutopulse();
  const test = useTestAutopulse();
  const disconnect = useDisconnectAutopulse();
  const [url, setUrl] = useState(stored.url ?? '');
  const [username, setUsername] = useState(stored.username ?? '');
  const [password, setPassword] = useState('');
  const [trigger, setTrigger] = useState(stored.trigger ?? '');
  const [paths, setPaths] = useState<Record<string, string>>(() =>
    Object.fromEntries(stored.paths.map((path) => [String(path.libraryId), path.path])),
  );

  // A stored password is reused only for the address it was saved for: once that differs it is typed again.
  const passwordStored = stored.configured && stored.password !== null;
  const reenter = passwordStored && urlTarget(url) !== urlTarget(stored.url ?? '');

  const body = (): AutopulseUpdateResource => ({
    url: url.trim(),
    username: username.trim(),
    // An empty field keeps the stored password, which is what the mask asks for.
    password: password !== '' ? password : passwordStored && !reenter ? SECRET_MASK : '',
    trigger: trigger.trim(),
    paths: libraries.map((library) => ({
      libraryId: library.id,
      path: (paths[String(library.id)] ?? '').trim(),
    })),
  });

  const errors = { ...fieldErrors(save.error), ...fieldErrors(test.error) };

  return (
    <MediaServerCard
      name="autopulse"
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
        placeholder="http://autopulse:2875"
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
      <TextInput
        label="Trigger"
        placeholder="wondarr"
        value={trigger}
        error={errors.trigger}
        onChange={(event) => setTrigger(event.currentTarget.value)}
      />

      {libraries.length > 0 && (
        <Stack gap="xs">
          <Text size="sm" fw={500}>
            Library folder in autopulse
          </Text>
          {libraries.map((library) => (
            <TextInput
              key={String(library.id)}
              label={library.name}
              placeholder={library.rootPath}
              value={paths[String(library.id)] ?? ''}
              error={errors.paths}
              onChange={(event) => {
                const value = event.currentTarget.value;

                setPaths((current) => ({ ...current, [String(library.id)]: value }));
              }}
            />
          ))}
        </Stack>
      )}
    </MediaServerCard>
  );
}

/** Settings → autopulse: the address, the login, the trigger and where each library lives for autopulse. */
export function AutopulseSettingsPage() {
  const state = useMediaServers();
  const libraries = useLibraries();
  const error = state.error ?? libraries.error;

  return (
    <Stack gap="lg">
      {(state.isPending || libraries.isPending) && error === null && <LoadingState />}

      {error !== null && <ErrorState message={error.message} />}

      {state.data !== undefined && libraries.data !== undefined && (
        <AutopulseForm
          key={`${String(state.data.autopulse.configured)}|${state.data.autopulse.url ?? ''}`}
          stored={state.data.autopulse}
          libraries={libraries.data}
        />
      )}
    </Stack>
  );
}

import { Stack, Text, TextInput, PasswordInput } from '@mantine/core';
import { useState } from 'react';
import {
  fieldErrors,
  useDisconnectJellyfin,
  useMediaServers,
  useSaveJellyfin,
  useTestJellyfin,
  type JellyfinResource,
  type JellyfinUpdateResource,
} from '../../api/mediaServers';
import { SECRET_MASK } from '../../api/notifications';
import { useLibraries } from '../../api/profiles';
import { ErrorState, LoadingState } from '../../components/DataState';
import { urlTarget } from '../../components/SchemaFields';
import { MediaServerCard } from './MediaServerCard';

type Library = { id: number | string; name: string; rootPath: string };

/** The Jellyfin form, started from what is stored. */
function JellyfinForm({ stored, libraries }: { stored: JellyfinResource; libraries: Library[] }) {
  const save = useSaveJellyfin();
  const test = useTestJellyfin();
  const disconnect = useDisconnectJellyfin();
  const [url, setUrl] = useState(stored.url ?? '');
  const [apiKey, setApiKey] = useState('');
  const [paths, setPaths] = useState<Record<string, string>>(() =>
    Object.fromEntries(stored.paths.map((path) => [String(path.libraryId), path.path])),
  );

  // A stored key is reused only for the address it was saved for: once that differs it is typed again.
  const keyStored = stored.configured && stored.apiKey !== null;
  const reenter = keyStored && urlTarget(url) !== urlTarget(stored.url ?? '');

  const body = (): JellyfinUpdateResource => ({
    url: url.trim(),
    // An empty field keeps the stored key, which is what the mask asks for.
    apiKey: apiKey !== '' ? apiKey : keyStored && !reenter ? SECRET_MASK : '',
    paths: libraries.map((library) => ({
      libraryId: library.id,
      path: (paths[String(library.id)] ?? '').trim(),
    })),
  });

  const errors = { ...fieldErrors(save.error), ...fieldErrors(test.error) };
  const unmatched = new Map(test.data?.unmatchedLibraries.map((library) => [String(library.libraryId), library.path]));

  return (
    <MediaServerCard
      name="Jellyfin"
      configured={stored.configured}
      testing={test.isPending}
      saving={save.isPending}
      disconnecting={disconnect.isPending}
      testResult={test.data}
      testError={test.error}
      saveError={save.error}
      disconnectError={disconnect.error}
      onTest={() => test.mutate(body())}
      onSave={() => save.mutate(body(), { onSuccess: () => setApiKey('') })}
      onDisconnect={(done) => disconnect.mutate(undefined, { onSuccess: done })}
    >
      <TextInput
        label="URL"
        placeholder="http://jellyfin:8096"
        value={url}
        error={errors.url}
        onChange={(event) => setUrl(event.currentTarget.value)}
      />
      <PasswordInput
        label={reenter ? 'API key *' : 'API key'}
        description={reenter ? 'Enter it again: the address changed.' : undefined}
        placeholder={keyStored && !reenter ? SECRET_MASK : undefined}
        value={apiKey}
        error={errors.apiKey}
        onChange={(event) => setApiKey(event.currentTarget.value)}
      />

      {libraries.length > 0 && (
        <Stack gap="xs">
          <Text size="sm" fw={500}>
            Library folder in Jellyfin
          </Text>
          {libraries.map((library) => {
            const missing = unmatched.get(String(library.id));

            return (
              <TextInput
                key={String(library.id)}
                label={library.name}
                placeholder={library.rootPath}
                value={paths[String(library.id)] ?? ''}
                error={missing === undefined ? errors.paths : `Jellyfin has no library at ${missing}`}
                onChange={(event) => {
                  const value = event.currentTarget.value;

                  setPaths((current) => ({ ...current, [String(library.id)]: value }));
                }}
              />
            );
          })}
        </Stack>
      )}
    </MediaServerCard>
  );
}

/** Settings → Jellyfin: the address, the API key and where each library lives on the server. */
export function JellyfinSettingsPage() {
  const state = useMediaServers();
  const libraries = useLibraries();
  const error = state.error ?? libraries.error;

  return (
    <Stack gap="lg">
      {(state.isPending || libraries.isPending) && error === null && (
        <LoadingState label="Loading the Jellyfin connection…" />
      )}

      {error !== null && <ErrorState message={error.message} />}

      {state.data !== undefined && libraries.data !== undefined && (
        <JellyfinForm
          key={`${String(state.data.jellyfin.configured)}|${state.data.jellyfin.url ?? ''}`}
          stored={state.data.jellyfin}
          libraries={libraries.data}
        />
      )}
    </Stack>
  );
}

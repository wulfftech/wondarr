import { Alert, Button, Card, Group, NumberInput, Select, Stack, Switch, Text, Title } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { CircleAlert } from 'lucide-react';
import { useState } from 'react';
import { useLibraries, useQualityProfiles, ValidationError } from '../../api/profiles';
import { useRequestSettings, useSaveRequestSettings, type RequestSettingsResource } from '../../api/requests';
import { ApprovalControl } from '../../components/ApprovalControl';
import { ErrorState, LoadingState } from '../../components/DataState';

/** The request settings: who may ask, where requested songs go, and what a new requester starts with. */
function RequestSettingsForm({ stored }: { stored: RequestSettingsResource }) {
  const save = useSaveRequestSettings();
  const profiles = useQualityProfiles().data ?? [];
  const libraries = useLibraries().data ?? [];
  const [draft, setDraft] = useState(stored);
  const [limit, setLimit] = useState<number | string>(Number(stored.newRequesterWeeklySongLimit));
  const errors = save.error instanceof ValidationError ? save.error.fields : {};
  const set = (change: Partial<RequestSettingsResource>) => setDraft((current) => ({ ...current, ...change }));

  // Nothing chosen is the API's default, so the field shows that one rather than looking empty.
  const profileId = draft.qualityProfileId ?? profiles[0]?.id ?? null;
  const libraryId = draft.libraryId ?? (libraries.find((library) => library.isDefault) ?? libraries[0])?.id ?? null;

  return (
    <Card withBorder padding="md" maw={560}>
      <form
        onSubmit={(event) => {
          event.preventDefault();
          save.mutate(
            { ...draft, newRequesterWeeklySongLimit: Number(limit) },
            { onSuccess: () => notifications.show({ message: 'Saved', color: 'green' }) },
          );
        }}
      >
        <Stack gap="md">
          <Switch
            label="Requests by Wondarr users"
            checked={draft.usersMayRequest}
            onChange={(event) => set({ usersMayRequest: event.currentTarget.checked })}
          />
          <Switch
            label="Request page with Plex sign-in"
            checked={draft.enabled}
            error={errors.enabled}
            onChange={(event) => set({ enabled: event.currentTarget.checked })}
          />
          <Select
            label="Quality profile"
            data={profiles.map((profile) => ({ value: String(profile.id), label: profile.name }))}
            value={profileId === null ? null : String(profileId)}
            allowDeselect={false}
            error={errors.qualityProfileId}
            onChange={(value) => set({ qualityProfileId: value === null ? null : Number(value) })}
          />
          <Select
            label="Library"
            data={libraries.map((library) => ({ value: String(library.id), label: library.name }))}
            value={libraryId === null ? null : String(libraryId)}
            allowDeselect={false}
            error={errors.libraryId}
            onChange={(value) => set({ libraryId: value === null ? null : Number(value) })}
          />

          <Title order={3} size="h4" mt="xs">
            New requesters
          </Title>
          <Stack gap={4} align="flex-start">
            <Text size="sm" fw={500} id="new-requester-approval">
              Approval
            </Text>
            <ApprovalControl
              aria-labelledby="new-requester-approval"
              value={draft.newRequesterApproval}
              onChange={(newRequesterApproval) => set({ newRequesterApproval })}
            />
          </Stack>
          <NumberInput
            label="Songs per week"
            description="0 to 500, 0 = no limit"
            w={200}
            min={0}
            max={500}
            allowDecimal={false}
            clampBehavior="strict"
            value={limit}
            error={errors.newRequesterWeeklySongLimit}
            onChange={setLimit}
          />

          {save.error !== null && Object.keys(errors).length === 0 && (
            <Alert color="red" icon={<CircleAlert size={16} />}>
              {save.error.message}
            </Alert>
          )}

          <Group justify="flex-end">
            <Button type="submit" loading={save.isPending} disabled={limit === ''}>
              Save
            </Button>
          </Group>
        </Stack>
      </form>
    </Card>
  );
}

/** Settings → Requests. */
export function RequestSettingsPage() {
  const settings = useRequestSettings();

  if (settings.isPending) {
    return <LoadingState />;
  }

  return settings.error !== null ? (
    <ErrorState message={settings.error.message} />
  ) : (
    <RequestSettingsForm stored={settings.data} />
  );
}

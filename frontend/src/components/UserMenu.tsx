import { ActionIcon, Alert, Badge, Button, Group, Menu, Modal, PasswordInput, Stack } from '@mantine/core';
import { CircleAlert, KeyRound, LogOut, UserRound } from 'lucide-react';
import { useState, type SyntheticEvent } from 'react';
import { ACCESS_LABELS } from '../api/access';
import { AuthUserUpdateError, useAuthUser, useCurrentUser, useSetAuthUser } from '../api/auth';
import { LOGOUT_PATH } from '../api/bootstrap';

const MIN_PASSWORD_LENGTH = 8;

/** A new password for the signed-in person; the username stays. */
function ChangePasswordForm({ onClose }: { onClose: () => void }) {
  const user = useAuthUser();
  const save = useSetAuthUser();
  const [password, setPassword] = useState('');
  const [confirm, setConfirm] = useState('');
  const [mismatch, setMismatch] = useState(false);

  const username = user.data?.username ?? null;
  const fields = save.error instanceof AuthUserUpdateError ? save.error.fieldErrors : {};
  const general = user.error ?? (fields.password === undefined ? save.error : null);

  function submit(event: SyntheticEvent<HTMLFormElement>): void {
    event.preventDefault();
    setMismatch(password !== confirm);

    if (password === confirm && username !== null) {
      save.mutate({ username, password }, { onSuccess: onClose });
    }
  }

  return (
    <form onSubmit={submit}>
      <Stack gap="md">
        <PasswordInput
          label="New password"
          description={`At least ${String(MIN_PASSWORD_LENGTH)} characters`}
          autoComplete="new-password"
          data-autofocus
          value={password}
          error={fields.password?.join(' ')}
          onChange={(event) => setPassword(event.currentTarget.value)}
        />
        <PasswordInput
          label="Confirm password"
          autoComplete="new-password"
          value={confirm}
          error={mismatch ? 'The passwords do not match.' : undefined}
          onChange={(event) => setConfirm(event.currentTarget.value)}
        />
        {general !== null && (
          <Alert color="red" icon={<CircleAlert size={16} />}>
            {general.message}
          </Alert>
        )}
        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>
            Cancel
          </Button>
          <Button type="submit" loading={save.isPending} disabled={username === null || password === ''}>
            Save
          </Button>
        </Group>
      </Stack>
    </form>
  );
}

/** The person icon at the end of the header: who is signed in, and the way out. */
export function UserMenu() {
  const { data: user, refetch } = useCurrentUser();
  const [changing, setChanging] = useState(false);

  return (
    <>
      <Menu position="bottom-end" withinPortal onOpen={() => void refetch()}>
        <Menu.Target>
          <ActionIcon variant="default" size="lg" aria-label="Account">
            <UserRound size={16} />
          </ActionIcon>
        </Menu.Target>
        <Menu.Dropdown miw={200}>
          <Group gap="xs" px="sm" py={6} justify="space-between" wrap="nowrap">
            {user.name !== null && <Menu.Label p={0}>{user.name}</Menu.Label>}
            <Badge variant="light">{ACCESS_LABELS[user.access]}</Badge>
          </Group>
          {user.hasPassword && (
            <Menu.Item leftSection={<KeyRound size={14} />} onClick={() => setChanging(true)}>
              Change password
            </Menu.Item>
          )}
          {user.id !== null && (
            <Menu.Item component="a" href={LOGOUT_PATH} leftSection={<LogOut size={14} />}>
              Sign out
            </Menu.Item>
          )}
        </Menu.Dropdown>
      </Menu>
      <Modal opened={changing} onClose={() => setChanging(false)} title="Change password">
        <ChangePasswordForm onClose={() => setChanging(false)} />
      </Modal>
    </>
  );
}

import {
  ActionIcon,
  Alert,
  Badge,
  Button,
  Card,
  Group,
  Menu,
  Modal,
  PasswordInput,
  SegmentedControl,
  Select,
  Stack,
  Switch,
  Table,
  Text,
  TextInput,
} from '@mantine/core';
import { CircleAlert, EllipsisVertical, Plus } from 'lucide-react';
import { useState, type SyntheticEvent } from 'react';
import { ACCESS_LABELS, ACCESS_OPTIONS, isAccessLevel, type AccessLevel } from '../../api/access';
import { useDomainSignIn } from '../../api/domainSignIn';
import { FieldsError } from '../../api/errors';
import {
  useAddUser,
  useMergeUser,
  usePasswordLink,
  useRemoveUser,
  useSeparateUser,
  useUpdateUser,
  useUsers,
  type PasswordLink,
  type User,
} from '../../api/users';
import { ErrorState, LoadingState } from '../../components/DataState';
import { DirectoryPicker, type DirectoryEntry } from '../../components/DirectoryPicker';
import { PasswordLinkField } from '../../components/PasswordLinkField';
import { formatDate } from '../../components/SongCells';

/** The value of the access list that clears a domain or proxy user's own level. */
const FROM_LIST = 'list';

function Problem({ message }: { message: string | null | undefined }) {
  return message === null || message === undefined ? null : (
    <Alert color="red" icon={<CircleAlert size={16} />}>
      {message}
    </Alert>
  );
}

/** The error that belongs to no field on screen. */
function otherError(error: Error | null, fields: string[]): string | null {
  if (error === null) {
    return null;
  }

  return error instanceof FieldsError && fields.some((field) => error.fieldErrors[field] !== undefined)
    ? null
    : error.message;
}

function LinkDialog({ user, link, onClose }: { user: string; link: PasswordLink; onClose: () => void }) {
  return (
    // The link is shown once: a stray click beside the dialog must not lose it.
    <Modal opened onClose={onClose} closeOnClickOutside={false} title="Password link">
      <Stack gap="md">
        <PasswordLinkField label={user} link={link} />
        <Group justify="flex-end">
          <Button onClick={onClose}>Done</Button>
        </Group>
      </Stack>
    </Modal>
  );
}

function AddUserDialog({ onClose }: { onClose: () => void }) {
  const add = useAddUser();
  const [username, setUsername] = useState('');
  const [access, setAccess] = useState<AccessLevel>('read');
  const [way, setWay] = useState<'link' | 'password'>('link');
  const [password, setPassword] = useState('');
  const errors = add.error instanceof FieldsError ? add.error.fieldErrors : {};

  if (add.data?.passwordLink != null) {
    return <LinkDialog user={add.data.user.name} link={add.data.passwordLink} onClose={onClose} />;
  }

  function submit(event: SyntheticEvent<HTMLFormElement>): void {
    event.preventDefault();
    add.mutate(
      { username: username.trim(), access, ...(way === 'password' ? { password } : {}) },
      {
        onSuccess: (answer) => {
          if (answer.passwordLink === null) {
            onClose();
          }
        },
      },
    );
  }

  return (
    <Modal
      opened
      onClose={onClose}
      // Closed mid-way, the link in the answer would be lost.
      closeOnClickOutside={!add.isPending}
      closeOnEscape={!add.isPending}
      withCloseButton={!add.isPending}
      title="Add user"
    >
      <form onSubmit={submit}>
        <Stack gap="md">
          <TextInput
            label="Username"
            autoComplete="off"
            maxLength={64}
            data-autofocus
            value={username}
            error={errors.username}
            onChange={(event) => setUsername(event.currentTarget.value)}
          />
          <Select
            label="Access"
            data={ACCESS_OPTIONS}
            value={access}
            allowDeselect={false}
            error={errors.access}
            onChange={(value) => {
              if (isAccessLevel(value)) {
                setAccess(value);
              }
            }}
          />
          <SegmentedControl<'link' | 'password'>
            aria-label="Password"
            value={way}
            data={[
              { value: 'link', label: 'Password link' },
              { value: 'password', label: 'Set password' },
            ]}
            onChange={setWay}
          />
          {way === 'password' && (
            <PasswordInput
              label="Password"
              description="At least 8 characters"
              autoComplete="new-password"
              value={password}
              error={errors.password}
              onChange={(event) => setPassword(event.currentTarget.value)}
            />
          )}
          <Problem message={otherError(add.error, ['username', 'access', 'password'])} />
          <Group justify="flex-end">
            <Button variant="default" disabled={add.isPending} onClick={onClose}>
              Cancel
            </Button>
            <Button
              type="submit"
              loading={add.isPending}
              disabled={username.trim() === '' || (way === 'password' && password === '')}
            >
              Add
            </Button>
          </Group>
        </Stack>
      </form>
    </Modal>
  );
}

function MergeDialog({ user, onClose }: { user: User; onClose: () => void }) {
  const merge = useMergeUser();
  const [picked, setPicked] = useState<DirectoryEntry[]>([]);
  const [keep, setKeep] = useState(true);
  const sid = picked[0]?.sid;
  const errors = merge.error instanceof FieldsError ? merge.error.fieldErrors : {};

  return (
    <Modal opened onClose={onClose} title={`Merge ${user.name}`}>
      <form
        onSubmit={(event) => {
          event.preventDefault();

          if (sid !== undefined) {
            // Nothing to keep without one.
            merge.mutate({ id: user.id, sid, keepPassword: keep && user.hasPassword }, { onSuccess: onClose });
          }
        }}
      >
        <Stack gap="md">
          <DirectoryPicker
            label="Domain account"
            usersOnly
            max={1}
            value={picked}
            error={errors.sid}
            onChange={setPicked}
          />
          {user.hasPassword && (
            <Switch
              label="Keep Wondarr password"
              checked={keep}
              // There is always an Admin with a password in Wondarr.
              disabled={user.isLastAdmin}
              error={keep ? errors.keepPassword : 'The Wondarr password is deleted.'}
              onChange={(event) => setKeep(event.currentTarget.checked)}
            />
          )}
          <Problem message={otherError(merge.error, ['sid', 'keepPassword'])} />
          <Group justify="flex-end">
            <Button variant="default" onClick={onClose}>
              Cancel
            </Button>
            <Button type="submit" loading={merge.isPending} disabled={sid === undefined}>
              Merge
            </Button>
          </Group>
        </Stack>
      </form>
    </Modal>
  );
}

function RemoveDialog({ user, onClose }: { user: User; onClose: () => void }) {
  const remove = useRemoveUser();

  return (
    <Modal opened onClose={onClose} title={`Remove ${user.name}`}>
      <Stack gap="md">
        <Text size="sm">Their requests are removed too.</Text>
        <Problem message={remove.error?.message} />
        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>
            Cancel
          </Button>
          <Button color="red" loading={remove.isPending} onClick={() => remove.mutate(user.id, { onSuccess: onClose })}>
            Remove
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}

function AccessCell({ user, onChange }: { user: User; onChange: (value: string) => void }) {
  // Only somebody the domain or the proxy lets in has a level on a list to fall back on.
  const listed = user.domainName !== null || user.proxyName !== null;
  const inherits = listed && user.ownAccess === null;

  return (
    <Group gap="xs" wrap="nowrap">
      <Select
        size="xs"
        w={120}
        aria-label={`Access, ${user.name}`}
        data={listed ? [{ value: FROM_LIST, label: 'From list' }, ...ACCESS_OPTIONS] : ACCESS_OPTIONS}
        value={inherits ? FROM_LIST : (user.ownAccess ?? user.access)}
        allowDeselect={false}
        disabled={user.isLastAdmin}
        onChange={(value) => {
          if (value !== null) {
            onChange(value);
          }
        }}
      />
      {inherits && (
        <Badge variant="light" size="sm">
          {ACCESS_LABELS[user.access]}
        </Badge>
      )}
    </Group>
  );
}

type Dialog = { kind: 'merge' | 'remove'; user: User } | { kind: 'link'; user: string; link: PasswordLink } | null;

function UserList({ users }: { users: User[] }) {
  const update = useUpdateUser();
  const link = usePasswordLink();
  const separate = useSeparateUser();
  const domain = useDomainSignIn();
  const [dialog, setDialog] = useState<Dialog>(null);
  const close = () => setDialog(null);
  const failure = update.error ?? link.error ?? separate.error;

  return (
    <Stack gap="md">
      <Problem message={failure?.message} />
      <Table.ScrollContainer minWidth={720}>
        <Table verticalSpacing="xs">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>Name</Table.Th>
              <Table.Th>Sign-in</Table.Th>
              <Table.Th>Access</Table.Th>
              <Table.Th>Enabled</Table.Th>
              <Table.Th>Last sign-in</Table.Th>
              <Table.Th w={60}>Actions</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {users.map((user) => {
              const local = user.hasPassword || (user.domainName === null && user.proxyName === null);

              return (
                <Table.Tr key={user.id}>
                  <Table.Td>
                    <Text size="sm" fw={500}>
                      {user.name}
                    </Text>
                  </Table.Td>
                  <Table.Td>
                    <Group gap={4} wrap="nowrap">
                      {local && <Badge variant="light">Local</Badge>}
                      {user.domainName !== null && <Badge variant="light">Domain</Badge>}
                      {user.proxyName !== null && <Badge variant="light">Proxy</Badge>}
                    </Group>
                  </Table.Td>
                  <Table.Td>
                    <AccessCell
                      user={user}
                      onChange={(value) => {
                        if (value === FROM_LIST) {
                          update.mutate({ id: user.id, change: { inheritAccess: true } });
                        } else if (isAccessLevel(value)) {
                          update.mutate({ id: user.id, change: { access: value } });
                        }
                      }}
                    />
                  </Table.Td>
                  <Table.Td>
                    <Switch
                      aria-label={`Enabled, ${user.name}`}
                      checked={user.enabled}
                      disabled={user.isLastAdmin}
                      onChange={(event) =>
                        update.mutate({ id: user.id, change: { enabled: event.currentTarget.checked } })
                      }
                    />
                  </Table.Td>
                  <Table.Td>{formatDate(user.lastSignInAt)}</Table.Td>
                  <Table.Td>
                    <Menu position="bottom-end" withinPortal>
                      <Menu.Target>
                        <ActionIcon variant="subtle" aria-label={`Actions for ${user.name}`}>
                          <EllipsisVertical size={16} />
                        </ActionIcon>
                      </Menu.Target>
                      <Menu.Dropdown>
                        <Menu.Item
                          onClick={() =>
                            link.mutate(user.id, {
                              onSuccess: (made) => setDialog({ kind: 'link', user: user.name, link: made }),
                            })
                          }
                        >
                          {user.hasPassword ? 'Reset password' : 'Password link'}
                        </Menu.Item>
                        {domain.data?.connected === true && user.domainName === null && (
                          <Menu.Item onClick={() => setDialog({ kind: 'merge', user })}>
                            Merge with domain account…
                          </Menu.Item>
                        )}
                        {user.domainName !== null && (
                          // Without a Wondarr password there would be no way in left.
                          <Menu.Item disabled={!user.hasPassword} onClick={() => separate.mutate(user.id)}>
                            Separate
                          </Menu.Item>
                        )}
                        <Menu.Item
                          color="red"
                          disabled={user.isLastAdmin}
                          onClick={() => setDialog({ kind: 'remove', user })}
                        >
                          Remove…
                        </Menu.Item>
                      </Menu.Dropdown>
                    </Menu>
                  </Table.Td>
                </Table.Tr>
              );
            })}
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>
      {dialog?.kind === 'link' && <LinkDialog user={dialog.user} link={dialog.link} onClose={close} />}
      {dialog?.kind === 'merge' && <MergeDialog user={dialog.user} onClose={close} />}
      {dialog?.kind === 'remove' && <RemoveDialog user={dialog.user} onClose={close} />}
    </Stack>
  );
}

/** Settings → Users. */
export function UsersSettingsPage() {
  const users = useUsers();
  const [adding, setAdding] = useState(false);

  if (users.isPending) {
    return <LoadingState />;
  }

  if (users.error !== null) {
    return <ErrorState message={users.error.message} />;
  }

  return (
    <Card withBorder padding="md">
      <Stack gap="md">
        <Group>
          <Button leftSection={<Plus size={16} />} onClick={() => setAdding(true)}>
            Add user
          </Button>
        </Group>
        <UserList users={users.data} />
      </Stack>
      {adding && <AddUserDialog onClose={() => setAdding(false)} />}
    </Card>
  );
}

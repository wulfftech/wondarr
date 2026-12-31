import { Badge, Button, Group, Modal, SegmentedControl, Stack, Text } from '@mantine/core';
import { useState } from 'react';
import { useLeaveDomain, type DomainSignIn, type LeftDomain } from '../../api/domainSignIn';
import { useUsers, type User } from '../../api/users';
import { LoadingState } from '../../components/DataState';
import { PasswordLinkField } from '../../components/PasswordLinkField';
import { AdminFields, fieldErrorsOf, generalError, NO_ADMIN, Problem } from './domainShared';

type Action = 'convert' | 'remove';

const ACTIONS = [
  { value: 'convert', label: 'Convert' },
  { value: 'remove', label: 'Remove' },
] satisfies { value: Action; label: string }[];

function UserChoice({ user, action, onChange }: { user: User; action: Action; onChange: (action: Action) => void }) {
  return (
    <Group justify="space-between" gap="xs" role="group" aria-label={user.name}>
      <Group gap="xs">
        <Text size="sm">{user.name}</Text>
        {user.hasPassword && (
          <Badge variant="light" size="sm">
            Has password
          </Badge>
        )}
      </Group>
      <SegmentedControl<Action>
        size="xs"
        aria-label={user.name}
        value={action}
        // The last Admin stays; the server refuses to remove them.
        data={ACTIONS.map((option) => ({ ...option, disabled: option.value === 'remove' && user.isLastAdmin }))}
        onChange={onChange}
      />
    </Group>
  );
}

/** The links the server gives once, for the converted users who had no password. */
function Links({ left, onDone }: { left: LeftDomain; onDone: () => void }) {
  return (
    <Stack gap="md">
      {left.links.map((link) => (
        <PasswordLinkField key={link.id} label={link.name} link={link} />
      ))}
      <Group justify="flex-end">
        <Button onClick={onDone}>Done</Button>
      </Group>
    </Stack>
  );
}

/** `onClose` gets the settings as they are now once the domain has been left. */
export function LeaveDialog({
  settings,
  onClose,
}: {
  settings: DomainSignIn;
  onClose: (state?: DomainSignIn) => void;
}) {
  const leave = useLeaveDomain();
  const users = useUsers();
  const [admin, setAdmin] = useState(NO_ADMIN);
  const [removed, setRemoved] = useState<ReadonlySet<number>>(() => new Set());
  const errors = fieldErrorsOf(leave.error);
  const domainUsers = (users.data ?? []).filter((user) => user.domainName !== null);
  const left = leave.data;
  const hasLinks = left !== undefined && left.links.length > 0;

  const choose = (ids: number[], action: Action) =>
    setRemoved((current) => {
      const next = new Set(current);

      for (const id of ids) {
        if (action === 'remove') {
          next.add(id);
        } else {
          next.delete(id);
        }
      }

      return next;
    });

  const removable = domainUsers.filter((user) => !user.isLastAdmin).map((user) => user.id);
  const all =
    removed.size === 0 ? 'convert' : removed.size === removable.length && removable.length > 0 ? 'remove' : '';

  return (
    <Modal
      opened
      onClose={() => onClose(left?.state)}
      // The links are shown once: a stray click beside the dialog must not lose them.
      closeOnClickOutside={!hasLinks && !leave.isPending}
      // Nor may it be closed while the answer that carries them is on its way.
      closeOnEscape={!leave.isPending}
      withCloseButton={!leave.isPending}
      title={hasLinks ? 'Password links' : `Leave ${settings.domain ?? 'domain'}`}
    >
      {hasLinks ? (
        <Links left={left} onDone={() => onClose(left.state)} />
      ) : (
        <form
          onSubmit={(event) => {
            event.preventDefault();
            leave.mutate(
              {
                ...admin,
                users: domainUsers.map((user) => ({
                  id: user.id,
                  action: removed.has(user.id) ? 'remove' : 'convert',
                })),
              },
              {
                onSuccess: (answer) => {
                  if (answer.links.length === 0) {
                    onClose(answer.state);
                  }
                },
              },
            );
          }}
        >
          <Stack gap="md">
            <Text size="sm">
              Everyone signed in with a domain account is signed out. Without an admin login, {settings.accountName}{' '}
              stays in the domain.
            </Text>
            {users.isPending && <LoadingState />}
            <Problem message={users.error?.message ?? null} />
            {domainUsers.length > 0 && (
              <Stack gap="xs">
                <Group justify="space-between" gap="xs">
                  <Text size="sm" fw={500}>
                    All domain users
                  </Text>
                  <SegmentedControl
                    size="xs"
                    aria-label="All domain users"
                    value={all}
                    data={ACTIONS}
                    onChange={(value) => choose(removable, value === 'remove' ? 'remove' : 'convert')}
                  />
                </Group>
                {domainUsers.map((user) => (
                  <UserChoice
                    key={user.id}
                    user={user}
                    action={removed.has(user.id) ? 'remove' : 'convert'}
                    onChange={(action) => choose([user.id], action)}
                  />
                ))}
                {removed.size > 0 && (
                  <Text size="sm" c="red">
                    Removed users lose their requests too.
                  </Text>
                )}
              </Stack>
            )}
            {/* An admin's password does not go over plain http. */}
            {settings.secure && <AdminFields value={admin} onChange={setAdmin} errors={errors} />}
            <Problem message={generalError(leave.error, ['adminUsername', 'adminPassword'])} />
            <Group justify="flex-end">
              <Button variant="default" disabled={leave.isPending} onClick={() => onClose()}>
                Cancel
              </Button>
              <Button type="submit" color="red" loading={leave.isPending} disabled={users.data === undefined}>
                Leave domain
              </Button>
            </Group>
          </Stack>
        </form>
      )}
    </Modal>
  );
}

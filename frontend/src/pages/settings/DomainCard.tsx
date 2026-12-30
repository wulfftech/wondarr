import {
  Alert,
  Badge,
  Button,
  Card,
  Code,
  CopyButton,
  Group,
  Input,
  Modal,
  MultiSelect,
  PasswordInput,
  SegmentedControl,
  Stack,
  Switch,
  Table,
  TagsInput,
  Text,
  TextInput,
  Title,
} from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import { Check, CircleAlert, User, Users } from 'lucide-react';
import { useState, type SyntheticEvent } from 'react';
import {
  useConnectDomain,
  useDomainDirectory,
  useDomainSignIn,
  useJoinDomain,
  useLeaveDomain,
  useMakeDomainCommand,
  useSaveDomainSignIn,
  useSetDomainHosts,
  useTestDomain,
  type AdminLogin,
  type DomainCheckItem,
  type DomainMatch,
  type DomainSignIn,
} from '../../api/domainSignIn';
import { FieldsError } from '../../api/errors';
import { ErrorState, LoadingState } from '../../components/DataState';
import { CheckList, CheckRow } from './CheckList';

const NO_ADMIN: AdminLogin = { adminUsername: '', adminPassword: '' };

function fieldErrorsOf(...errors: (Error | null)[]): Record<string, string> {
  const fields: Record<string, string> = {};

  for (const error of errors) {
    if (error instanceof FieldsError) {
      Object.assign(fields, error.fieldErrors);
    }
  }

  return fields;
}

/** The message that belongs to no field on screen. */
function generalError(error: Error | null, shown: string[]): string | null {
  if (error === null) {
    return null;
  }

  return error instanceof FieldsError && shown.some((field) => error.fieldErrors[field] !== undefined)
    ? null
    : error.message;
}

function Problem({ message }: { message: string | null }) {
  return message === null ? null : (
    <Alert color="red" icon={<CircleAlert size={16} />}>
      {message}
    </Alert>
  );
}

function AdminFields({
  value,
  onChange,
  errors,
}: {
  value: AdminLogin;
  onChange: (value: AdminLogin) => void;
  errors: Record<string, string>;
}) {
  return (
    <>
      <TextInput
        label="Admin username"
        value={value.adminUsername}
        error={errors.adminUsername}
        autoComplete="off"
        onChange={(event) => {
          onChange({ ...value, adminUsername: event.currentTarget.value });
        }}
      />
      <PasswordInput
        label="Admin password"
        value={value.adminPassword}
        error={errors.adminPassword}
        // "off" is ignored for a password field; this keeps Wondarr's own login from being filled in here.
        autoComplete="new-password"
        onChange={(event) => {
          onChange({ ...value, adminPassword: event.currentTarget.value });
        }}
      />
    </>
  );
}

type Way = 'join' | 'command';

function ConnectForm({ settings }: { settings: DomainSignIn }) {
  const join = useJoinDomain();
  const makeCommand = useMakeDomainCommand();
  const connect = useConnectDomain();
  const [way, setWay] = useState<Way>('join');
  const [domain, setDomain] = useState('');
  const [controller, setController] = useState('');
  const [hosts, setHosts] = useState(settings.currentHost === null ? [] : [settings.currentHost]);
  const [admin, setAdmin] = useState(NO_ADMIN);

  const errors = fieldErrorsOf(join.error, makeCommand.error, connect.error);
  const shown = ['domain', 'controller', 'hosts', ...(way === 'join' ? ['adminUsername', 'adminPassword'] : [])];
  const place = {
    domain: domain.trim(),
    controller: controller.trim() === '' ? null : controller.trim(),
    hosts,
  };

  /** A command belongs to what was typed when it was made. */
  function forget(): void {
    join.reset();
    makeCommand.reset();
    connect.reset();
  }

  function submit(event: SyntheticEvent<HTMLFormElement>): void {
    event.preventDefault();

    if (way === 'join') {
      join.mutate(
        { ...place, ...admin },
        {
          onSettled: () => {
            setAdmin((typed) => ({ ...typed, adminPassword: '' }));
          },
        },
      );
    } else if (makeCommand.data === undefined) {
      makeCommand.mutate(place);
    } else {
      connect.mutate();
    }
  }

  return (
    <form onSubmit={submit}>
      <Stack gap="md">
        <SegmentedControl<Way>
          aria-label="How to connect"
          value={way}
          data={[
            { value: 'join', label: 'Join domain' },
            { value: 'command', label: 'Use a command' },
          ]}
          onChange={(value) => {
            setWay(value);
            forget();
          }}
        />
        <TextInput
          label="Domain name"
          placeholder="example.lan"
          value={domain}
          error={errors.domain}
          onChange={(event) => {
            setDomain(event.currentTarget.value);
            forget();
          }}
        />
        <TextInput
          label="Domain controller"
          placeholder="Automatic"
          value={controller}
          error={errors.controller}
          onChange={(event) => {
            setController(event.currentTarget.value);
            forget();
          }}
        />
        {way === 'join' && <AdminFields value={admin} onChange={setAdmin} errors={errors} />}
        <TagsInput
          label="Web addresses"
          value={hosts}
          error={errors.hosts}
          onChange={(value) => {
            setHosts(value);
            forget();
          }}
        />
        {way === 'command' && makeCommand.data !== undefined && (
          <Input.Wrapper label="Run as a domain admin" labelElement="div">
            <Group gap="xs" wrap="nowrap" align="flex-start">
              <Code
                block
                data-testid="domain-command"
                style={{ flex: 1, whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}
              >
                {makeCommand.data}
              </Code>
              <CopyButton value={makeCommand.data}>
                {({ copied, copy }) => (
                  <Button variant="light" size="xs" onClick={copy}>
                    {copied ? 'Copied' : 'Copy'}
                  </Button>
                )}
              </CopyButton>
            </Group>
          </Input.Wrapper>
        )}
        <Problem message={generalError(join.error ?? makeCommand.error ?? connect.error, shown)} />
        <Group>
          <Button type="submit" loading={join.isPending || makeCommand.isPending || connect.isPending}>
            {way === 'join' ? 'Join domain' : makeCommand.data === undefined ? 'Make command' : 'Connect'}
          </Button>
        </Group>
      </Stack>
    </form>
  );
}

const CHECK_LABELS: Record<string, string> = {
  controller: 'Domain controller',
  account: 'Account',
  allowed: 'Allowed groups and users',
  hosts: 'Web addresses',
};

const CHECK_PROBLEMS: Record<string, string> = {
  Unreachable: 'No answer',
  DomainNotFound: 'Not found',
  ClockSkew: 'Clocks differ',
  NotAllowed: 'Refused',
  WrongPassword: 'Refused',
  AccountUnavailable: 'Disabled',
  PasswordExpired: 'Expired',
  WeakEncryption: 'No AES',
  CommandPassword: 'Command password',
  Unexpected: 'Failed',
  None: 'Empty',
};

function checkVerdict(item: DomainCheckItem): string {
  if (item.ok) {
    return 'OK';
  }

  const problem = item.problem ?? 'Unexpected';

  // Anything that is not a known failure is the list of names the domain does not have.
  return CHECK_PROBLEMS[problem] ?? `Missing: ${problem}`;
}

/** A dialog that asks for an admin's login and then does one thing with it. */
function HostsDialog({ settings, onClose }: { settings: DomainSignIn; onClose: () => void }) {
  const save = useSetDomainHosts();
  const [hosts, setHosts] = useState(settings.hosts);
  const [admin, setAdmin] = useState(NO_ADMIN);
  const errors = fieldErrorsOf(save.error);

  return (
    <Modal opened onClose={onClose} title="Web addresses">
      <form
        onSubmit={(event) => {
          event.preventDefault();
          save.mutate({ ...admin, hosts }, { onSuccess: onClose });
        }}
      >
        <Stack gap="md">
          <TagsInput label="Web addresses" value={hosts} error={errors.hosts} onChange={setHosts} />
          <AdminFields value={admin} onChange={setAdmin} errors={errors} />
          <Problem message={generalError(save.error, ['hosts', 'adminUsername', 'adminPassword'])} />
          <Group justify="flex-end">
            <Button variant="default" onClick={onClose}>
              Cancel
            </Button>
            <Button type="submit" loading={save.isPending}>
              Save
            </Button>
          </Group>
        </Stack>
      </form>
    </Modal>
  );
}

function LeaveDialog({ settings, onClose }: { settings: DomainSignIn; onClose: () => void }) {
  const leave = useLeaveDomain();
  const [admin, setAdmin] = useState(NO_ADMIN);
  const errors = fieldErrorsOf(leave.error);

  return (
    <Modal opened onClose={onClose} title={`Leave ${settings.domain ?? 'domain'}`}>
      <form
        onSubmit={(event) => {
          event.preventDefault();
          leave.mutate(admin, { onSuccess: onClose });
        }}
      >
        <Stack gap="md">
          <Text size="sm">
            Everyone signed in with a domain account is signed out. Without an admin login, {settings.accountName} stays
            in the domain.
          </Text>
          {/* An admin's password does not go over plain http. */}
          {settings.secure && <AdminFields value={admin} onChange={setAdmin} errors={errors} />}
          <Problem message={generalError(leave.error, ['adminUsername', 'adminPassword'])} />
          <Group justify="flex-end">
            <Button variant="default" onClick={onClose}>
              Cancel
            </Button>
            <Button type="submit" color="red" loading={leave.isPending}>
              Leave domain
            </Button>
          </Group>
        </Stack>
      </form>
    </Modal>
  );
}

type Entry = Pick<DomainMatch, 'sid' | 'name' | 'kind'> & { fullName?: string | null };

/** Groups and users out of the domain's own directory; nothing else can be put in. */
function DirectoryPicker({
  value,
  onChange,
  error,
}: {
  value: Entry[];
  onChange: (value: Entry[]) => void;
  error?: string | undefined;
}) {
  const [term, setTerm] = useState('');
  const [opened, setOpened] = useState(false);
  const [debounced] = useDebouncedValue(term.trim(), 250);
  const directory = useDomainDirectory(debounced, opened);

  const found = directory.data ?? [];
  // What is picked stays known when the list no longer shows it.
  const entries = new Map<string, Entry>([...value, ...found].map((entry) => [entry.sid, entry]));
  const ofKind = (kind: Entry['kind']) =>
    [...entries.values()].filter((entry) => entry.kind === kind).map(({ sid, name }) => ({ value: sid, label: name }));

  return (
    <MultiSelect
      label="Allowed groups and users"
      searchable
      hidePickedOptions
      data={[
        { group: 'Groups', items: ofKind('group') },
        { group: 'Users', items: ofKind('user') },
      ]}
      value={value.map((entry) => entry.sid)}
      searchValue={term}
      error={error ?? directory.error?.message}
      loading={opened && directory.isFetching}
      maxDropdownHeight={320}
      // The server has searched already, in more names than the one shown.
      filter={({ options }) => options}
      nothingFoundMessage={opened && directory.isSuccess && !directory.isFetching ? 'No matches' : undefined}
      renderOption={({ option }) => {
        const entry = entries.get(option.value);

        return (
          <Group gap="xs" wrap="nowrap">
            {entry?.kind === 'group' ? <Users size={16} aria-hidden /> : <User size={16} aria-hidden />}
            <Text size="sm">{option.label}</Text>
            {entry?.fullName != null && (
              <Text size="sm" c="dimmed" truncate>
                {entry.fullName}
              </Text>
            )}
          </Group>
        );
      }}
      onKeyDown={(event) => {
        // Enter takes the marked entry. With none marked it must not send the form with half a name typed.
        if (event.key === 'Enter' && term !== '') {
          event.preventDefault();
        }
      }}
      onSearchChange={setTerm}
      onDropdownOpen={() => {
        setOpened(true);
      }}
      onDropdownClose={() => {
        setOpened(false);
      }}
      onChange={(sids) => {
        onChange(sids.flatMap((sid) => entries.get(sid) ?? []));
      }}
    />
  );
}

function ConnectedForm({ settings }: { settings: DomainSignIn }) {
  const save = useSaveDomainSignIn();
  const test = useTestDomain();
  const [allowed, setAllowed] = useState<Entry[]>(settings.allowed);
  const [windowsSignIn, setWindowsSignIn] = useState(settings.windowsSignIn);
  const [dialog, setDialog] = useState<'hosts' | 'leave' | null>(null);
  const errors = fieldErrorsOf(save.error);

  /** A result belongs to what was tested or saved; it goes when that changes. */
  function forget(): void {
    save.reset();
    test.reset();
  }

  return (
    <>
      <form
        onSubmit={(event) => {
          event.preventDefault();
          test.reset();
          save.mutate(
            { allowed: allowed.map((entry) => entry.sid), windowsSignIn },
            {
              onSuccess: (saved) => {
                setAllowed(saved.allowed);
              },
            },
          );
        }}
      >
        <Stack gap="md">
          <Table variant="vertical" withTableBorder={false}>
            <Table.Tbody>
              <Table.Tr>
                <Table.Th w={180}>Name</Table.Th>
                <Table.Td>{settings.domain}</Table.Td>
              </Table.Tr>
              {settings.controller !== null && (
                <Table.Tr>
                  <Table.Th>Domain controller</Table.Th>
                  <Table.Td>{settings.controller}</Table.Td>
                </Table.Tr>
              )}
              <Table.Tr>
                <Table.Th>Account</Table.Th>
                <Table.Td>{settings.accountName}</Table.Td>
              </Table.Tr>
              <Table.Tr>
                <Table.Th>Web addresses</Table.Th>
                <Table.Td>
                  <Group justify="space-between" wrap="nowrap">
                    <span>{settings.hosts.join(', ')}</span>
                    <Button
                      variant="default"
                      size="xs"
                      aria-label="Change web addresses"
                      disabled={!settings.secure}
                      onClick={() => {
                        setDialog('hosts');
                      }}
                    >
                      Change
                    </Button>
                  </Group>
                </Table.Td>
              </Table.Tr>
            </Table.Tbody>
          </Table>
          <DirectoryPicker
            value={allowed}
            error={errors.allowed}
            onChange={(value) => {
              setAllowed(value);
              forget();
            }}
          />
          <Switch
            label="Windows sign-in"
            checked={windowsSignIn}
            onChange={(event) => {
              setWindowsSignIn(event.currentTarget.checked);
              forget();
            }}
          />
          {test.data !== undefined && (
            <CheckList>
              {test.data.map((item) => (
                <CheckRow
                  key={item.name}
                  label={CHECK_LABELS[item.name] ?? item.name}
                  ok={item.ok}
                  verdict={checkVerdict(item)}
                />
              ))}
            </CheckList>
          )}
          <Problem message={generalError(save.error, ['allowed']) ?? test.error?.message ?? null} />
          {save.isSuccess && (
            <Alert color="green" role="status">
              Saved
            </Alert>
          )}
          <Group>
            <Button type="submit" loading={save.isPending}>
              Save
            </Button>
            <Button
              variant="default"
              loading={test.isPending}
              onClick={() => {
                save.reset();
                test.mutate();
              }}
            >
              Test
            </Button>
            <Button
              variant="subtle"
              color="red"
              onClick={() => {
                setDialog('leave');
              }}
            >
              Leave domain
            </Button>
          </Group>
        </Stack>
      </form>
      {dialog === 'hosts' && (
        <HostsDialog
          settings={settings}
          onClose={() => {
            setDialog(null);
          }}
        />
      )}
      {dialog === 'leave' && (
        <LeaveDialog
          settings={settings}
          onClose={() => {
            setDialog(null);
          }}
        />
      )}
    </>
  );
}

/** Settings → General → Domain: sign-in with the accounts of a Windows or Samba domain. */
export function DomainCard() {
  const settings = useDomainSignIn();

  return (
    <Card withBorder padding="md">
      <Stack gap="md">
        <Group justify="space-between">
          <Title order={4}>Domain</Title>
          {settings.data?.connected === true && (
            <Badge color="green" variant="light" leftSection={<Check size={12} />}>
              Connected
            </Badge>
          )}
        </Group>
        {settings.isPending ? (
          <LoadingState label="Loading…" />
        ) : settings.isError ? (
          <ErrorState title="The domain settings could not be loaded" message={settings.error.message} />
        ) : settings.data.connected ? (
          <ConnectedForm settings={settings.data} />
        ) : settings.data.secure ? (
          <ConnectForm settings={settings.data} />
        ) : (
          <Problem message="Open Wondarr by its https address to connect a domain." />
        )}
      </Stack>
    </Card>
  );
}

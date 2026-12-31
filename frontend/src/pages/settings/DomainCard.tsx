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
  SegmentedControl,
  Stack,
  Switch,
  Table,
  TagsInput,
  TextInput,
  Title,
} from '@mantine/core';
import { useQueryClient } from '@tanstack/react-query';
import { Check, User, Users } from 'lucide-react';
import { useState, type SyntheticEvent } from 'react';
import {
  useConnectDomain,
  useDomainSignIn,
  useJoinDomain,
  useMakeDomainCommand,
  useSaveDomainSignIn,
  useSetDomainHosts,
  useTestDomain,
  DOMAIN_SIGN_IN_QUERY_KEY,
  type DomainCheckItem,
  type DomainAllowed,
  type DomainSignIn,
} from '../../api/domainSignIn';
import { ErrorState, LoadingState } from '../../components/DataState';
import { AllowedRow } from '../../components/AllowedRows';
import { DirectoryPicker } from '../../components/DirectoryPicker';
import { CheckList, CheckRow } from './CheckList';
import { AdminFields, fieldErrorsOf, generalError, NO_ADMIN, Problem } from './domainShared';
import { LeaveDialog } from './LeaveDialog';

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
          <Input.Wrapper
            label="Command"
            description="Run as a domain admin, or an account that can manage computer accounts"
            labelElement="div"
          >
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

function ConnectedForm({ settings, onLeave }: { settings: DomainSignIn; onLeave: () => void }) {
  const save = useSaveDomainSignIn();
  const test = useTestDomain();
  const [allowed, setAllowed] = useState<DomainAllowed[]>(settings.allowed);
  const [windowsSignIn, setWindowsSignIn] = useState(settings.windowsSignIn);
  const stored = JSON.stringify([settings.allowed, settings.windowsSignIn]);
  const [seen, setSeen] = useState(stored);

  // The list also changes on the Users page. Saving an older copy would let somebody back in.
  if (stored !== seen) {
    setSeen(stored);
    setAllowed(settings.allowed);
    setWindowsSignIn(settings.windowsSignIn);
  }

  const [dialog, setDialog] = useState<'hosts' | null>(null);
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
            { allowed: allowed.map(({ sid, access }) => ({ sid, access })), windowsSignIn },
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
          <Input.Wrapper label="Allowed groups and users" labelElement="div">
            <Stack gap="xs">
              {allowed.map((entry) => (
                <AllowedRow
                  key={entry.sid}
                  name={entry.name}
                  icon={entry.kind === 'group' ? <Users size={16} aria-hidden /> : <User size={16} aria-hidden />}
                  access={entry.access}
                  onAccess={(access) => {
                    setAllowed(allowed.map((other) => (other === entry ? { ...entry, access } : other)));
                    forget();
                  }}
                  onRemove={() => {
                    setAllowed(allowed.filter((other) => other !== entry));
                    forget();
                  }}
                />
              ))}
              <DirectoryPicker
                label="Add a group or user"
                value={[]}
                exclude={allowed.map((entry) => entry.sid)}
                error={errors.allowed}
                onChange={(picked) => {
                  setAllowed([
                    ...allowed,
                    ...picked.map(({ sid, name, kind }) => ({ sid, name, kind, access: 'read' as const })),
                  ]);
                  forget();
                }}
              />
            </Stack>
          </Input.Wrapper>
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
            <Button variant="subtle" color="red" onClick={onLeave}>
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
    </>
  );
}

/** Settings → General → Domain: sign-in with the accounts of a Windows or Samba domain. */
export function DomainCard() {
  const settings = useDomainSignIn();
  const queryClient = useQueryClient();
  // Held here, and as the settings were, so the dialog stays up whatever the form below does meanwhile.
  const [leaving, setLeaving] = useState<DomainSignIn | null>(null);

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
          <ConnectedForm settings={settings.data} onLeave={() => setLeaving(settings.data)} />
        ) : settings.data.secure ? (
          <ConnectForm settings={settings.data} />
        ) : (
          <Problem message="Open Wondarr by its https address to connect a domain." />
        )}
        {leaving !== null && (
          <LeaveDialog
            settings={leaving}
            onClose={(state) => {
              setLeaving(null);

              if (state !== undefined) {
                queryClient.setQueryData(DOMAIN_SIGN_IN_QUERY_KEY, state);
              } else {
                void queryClient.invalidateQueries({ queryKey: DOMAIN_SIGN_IN_QUERY_KEY });
              }
            }}
          />
        )}
      </Stack>
    </Card>
  );
}

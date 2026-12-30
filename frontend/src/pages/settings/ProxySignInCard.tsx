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
  Stack,
  Switch,
  TagsInput,
  Text,
  TextInput,
  Title,
} from '@mantine/core';
import { CircleAlert } from 'lucide-react';
import { useState } from 'react';
import {
  ProxySignInError,
  useCheckProxy,
  useNewProxyKey,
  useProxySignIn,
  useSaveProxySignIn,
  type ProxyCheckResult,
  type ProxySignIn,
} from '../../api/proxySignIn';
import { ErrorState, LoadingState } from '../../components/DataState';
import { LoginRuleGate } from './LoginRuleGate';

const MASK = '••••••••';

function passed(result: ProxyCheckResult): boolean {
  return result.keyReceived && result.userHeader === 'received';
}

const HEADER_VERDICTS: Record<ProxyCheckResult['userHeader'], string> = {
  unknown: 'Not tested',
  received: 'Received',
  missing: 'Missing',
  notOverwritten: 'Not overwritten',
};

function CheckRow({ label, ok, verdict }: { label: string; ok: boolean; verdict: string }) {
  return (
    <Group justify="space-between" component="li">
      <Text size="sm">{label}</Text>
      <Badge color={ok ? 'green' : 'red'} variant="light">
        {verdict}
      </Badge>
    </Group>
  );
}

function CheckResult({ result, userHeader }: { result: ProxyCheckResult; userHeader: string }) {
  return (
    <Stack gap="xs">
      <Stack component="ul" gap={6} p={0} m={0} aria-label="Test">
        <CheckRow label="Key" ok={result.keyReceived} verdict={result.keyReceived ? 'Received' : 'Not received'} />
        {result.keyReceived && (
          <CheckRow
            label="User header"
            ok={result.userHeader === 'received'}
            verdict={result.user ?? HEADER_VERDICTS[result.userHeader]}
          />
        )}
      </Stack>
      {result.userHeader === 'notOverwritten' && (
        <Alert color="red" icon={<CircleAlert size={16} />}>
          The proxy passes on a {userHeader} header sent by the browser. Set it to overwrite the header, then test
          again.
        </Alert>
      )}
    </Stack>
  );
}

function KeyRow({ settings, onNewKey }: { settings: ProxySignIn; onNewKey: () => void }) {
  const newKey = useNewProxyKey();
  const [confirming, setConfirming] = useState(false);
  const key = settings.key ?? '';

  function make(): void {
    newKey.mutate(undefined, {
      onSuccess: onNewKey,
      onSettled: () => {
        setConfirming(false);
      },
    });
  }

  return (
    <Input.Wrapper label="Header to add in the proxy" labelElement="div" error={newKey.error?.message}>
      <Group gap="xs" wrap="nowrap">
        <Code data-testid="proxy-key" style={{ flex: 1, overflowWrap: 'anywhere' }}>
          {settings.keyHeader}: {MASK}
          {key.slice(-4)}
        </Code>
        <CopyButton value={key}>
          {({ copied, copy }) => (
            <Button variant="light" size="xs" onClick={copy}>
              {copied ? 'Copied' : 'Copy key'}
            </Button>
          )}
        </CopyButton>
        <Button
          variant="default"
          size="xs"
          loading={newKey.isPending}
          onClick={() => {
            if (settings.enabled) {
              setConfirming(true);
            } else {
              make();
            }
          }}
        >
          New key
        </Button>
      </Group>
      <Modal
        opened={confirming}
        onClose={() => {
          setConfirming(false);
        }}
        title="New proxy key"
      >
        <Stack gap="md">
          <Text size="sm">Proxy sign-in stops until the proxy has the new key.</Text>
          <Group justify="flex-end">
            <Button
              variant="default"
              onClick={() => {
                setConfirming(false);
              }}
            >
              Cancel
            </Button>
            <Button color="red" loading={newKey.isPending} onClick={make}>
              Make new key
            </Button>
          </Group>
        </Stack>
      </Modal>
    </Input.Wrapper>
  );
}

function ProxySignInForm({ settings }: { settings: ProxySignIn }) {
  const save = useSaveProxySignIn();
  const check = useCheckProxy();
  const [enabled, setEnabled] = useState(settings.enabled);
  const [userHeader, setUserHeader] = useState(settings.userHeader);
  const [allowedUsers, setAllowedUsers] = useState(settings.allowedUsers);

  const header = userHeader.trim();
  const fieldErrors = {
    ...(check.error instanceof ProxySignInError ? check.error.fieldErrors : {}),
    ...(save.error instanceof ProxySignInError ? save.error.fieldErrors : {}),
  };
  const failure = save.error ?? check.error;
  const general =
    failure !== null && fieldErrors.userHeader === undefined && fieldErrors.allowedUsers === undefined
      ? failure.message
      : null;

  /** A result belongs to what was tested or saved; it goes when any of that changes. */
  function forget(): void {
    check.reset();
    save.reset();
  }

  /** Switching on, or moving to another header, goes through the proxy first: the server wants to see it pass. */
  async function submit(): Promise<void> {
    save.reset();

    if (enabled && (!settings.enabled || header.toLowerCase() !== settings.userHeader.toLowerCase())) {
      const result = await check.mutateAsync(header).catch(() => null);

      if (result === null || !passed(result)) {
        return;
      }
    }

    save.mutate({ enabled, userHeader: header, allowedUsers });
  }

  return (
    <form
      onSubmit={(event) => {
        event.preventDefault();
        void submit();
      }}
    >
      <Stack gap="md">
        <Switch
          label="Sign in through the proxy"
          checked={enabled}
          onChange={(event) => {
            setEnabled(event.currentTarget.checked);
            forget();
          }}
        />
        <KeyRow settings={settings} onNewKey={forget} />
        <TextInput
          label="User header"
          value={userHeader}
          error={fieldErrors.userHeader}
          onChange={(event) => {
            setUserHeader(event.currentTarget.value);
            forget();
          }}
        />
        <TagsInput
          label="Allowed users"
          value={allowedUsers}
          error={fieldErrors.allowedUsers}
          onChange={(users) => {
            setAllowedUsers(users);
            forget();
          }}
        />
        {check.data !== undefined && <CheckResult result={check.data} userHeader={header} />}
        {general !== null && (
          <Alert color="red" icon={<CircleAlert size={16} />}>
            {general}
          </Alert>
        )}
        {save.isSuccess && (
          <Alert color="green" role="status">
            Saved
          </Alert>
        )}
        <Group>
          <Button type="submit" loading={save.isPending || check.isPending}>
            Save
          </Button>
          <Button
            variant="default"
            loading={check.isPending}
            onClick={() => {
              save.reset();
              check.mutate(header);
            }}
          >
            Test
          </Button>
        </Group>
      </Stack>
    </form>
  );
}

function ProxySignInSettings() {
  const settings = useProxySignIn();

  if (settings.isPending) {
    return <LoadingState label="Loading…" />;
  }

  if (settings.isError) {
    return <ErrorState title="The proxy sign-in settings could not be loaded" message={settings.error.message} />;
  }

  return <ProxySignInForm settings={settings.data} />;
}

/** Settings → General → Proxy sign-in: for Authelia, Authentik and others that send the user's name in a header. */
export function ProxySignInCard() {
  return (
    <Card withBorder padding="md">
      <Stack gap="md">
        <Title order={4}>Proxy sign-in</Title>
        <LoginRuleGate>
          <ProxySignInSettings />
        </LoginRuleGate>
      </Stack>
    </Card>
  );
}

import { Alert, Button, Group, Modal, Stack, Text } from '@mantine/core';
import { CircleAlert } from 'lucide-react';
import { useState, type ReactNode } from 'react';
import { useRequireLogin, useSecuritySettings } from '../../api/securitySettings';
import { ErrorState, LoadingState } from '../../components/DataState';

/**
 * Shows a sign-in feature only when everyone has to sign in: with the login skipped for some or for all, a list of
 * allowed people would keep nobody out. Otherwise it offers the way there.
 */
export function LoginRuleGate({ children }: { children: ReactNode }) {
  const settings = useSecuritySettings();
  const requireLogin = useRequireLogin();
  const [confirming, setConfirming] = useState(false);
  const close = () => {
    setConfirming(false);
  };

  if (settings.isPending) {
    return <LoadingState label="Loading…" />;
  }

  if (settings.isError) {
    return <ErrorState title="The login settings could not be loaded" message={settings.error.message} />;
  }

  if (settings.data.loginRule === 'everyone') {
    return children;
  }

  return (
    <Stack gap="sm">
      <Alert color="red" icon={<CircleAlert size={16} />}>
        {settings.data.loginRule === 'localNetworkSkips'
          ? 'The local network skips the login, so an allowed list would have no effect.'
          : 'The login is off, so an allowed list would have no effect.'}
      </Alert>
      {requireLogin.isError && (
        <Alert color="red" icon={<CircleAlert size={16} />}>
          {requireLogin.error.message}
        </Alert>
      )}
      <Group>
        <Button
          disabled={settings.data.loginRuleLocked}
          onClick={() => {
            setConfirming(true);
          }}
        >
          Require the login everywhere
        </Button>
      </Group>
      <Modal opened={confirming} onClose={close} title="Require the login everywhere">
        <Stack gap="md">
          <Text size="sm">This browser is asked for Wondarr&apos;s own username and password from now on.</Text>
          <Group justify="flex-end">
            <Button variant="default" onClick={close}>
              Cancel
            </Button>
            <Button
              loading={requireLogin.isPending}
              onClick={() => {
                requireLogin.mutate(undefined, { onSettled: close });
              }}
            >
              Require it
            </Button>
          </Group>
        </Stack>
      </Modal>
    </Stack>
  );
}

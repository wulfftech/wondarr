import { Alert, Button, Group, Stack } from '@mantine/core';
import { CircleAlert } from 'lucide-react';
import type { ReactNode } from 'react';
import { useRequireLogin, useSecuritySettings } from '../../api/securitySettings';
import { ErrorState, LoadingState } from '../../components/DataState';

/**
 * Shows a sign-in feature only when everyone has to sign in: with the login skipped for some or for all, a list of
 * allowed people would keep nobody out. Otherwise it offers the way there.
 */
export function LoginRuleGate({ children }: { children: ReactNode }) {
  const settings = useSecuritySettings();
  const requireLogin = useRequireLogin();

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
          loading={requireLogin.isPending}
          disabled={settings.data.loginRuleLocked}
          onClick={() => {
            requireLogin.mutate();
          }}
        >
          Require the login everywhere
        </Button>
      </Group>
    </Stack>
  );
}

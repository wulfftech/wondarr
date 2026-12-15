import { Alert, Button, Card, Group, Modal, Stack, Text, Title } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { CircleAlert, CircleCheck } from 'lucide-react';
import { useState, type ReactNode } from 'react';
import { ValidationError } from '../../api/profiles';
import type { MediaServerTestResource } from '../../api/mediaServers';

/** The alert text of a failed call that no input carries. */
function alertText(error: Error | null): string | null {
  if (error === null || (error instanceof ValidationError && Object.keys(error.fields).length > 0)) {
    return null;
  }

  return error.message;
}

/**
 * The frame both media servers share: the fields, the test result, Test, Save and Disconnect. The
 * fields are the caller's, because Jellyfin and Navidrome ask for different things.
 */
export function MediaServerCard({
  name,
  configured,
  testing,
  saving,
  disconnecting,
  testResult,
  testError,
  saveError,
  disconnectError,
  onTest,
  onSave,
  onDisconnect,
  children,
}: {
  name: string;
  configured: boolean;
  testing: boolean;
  saving: boolean;
  disconnecting: boolean;
  testResult: MediaServerTestResource | undefined;
  testError: Error | null;
  saveError: Error | null;
  disconnectError: Error | null;
  onTest: () => void;
  onSave: () => void;
  onDisconnect: (done: () => void) => void;
  children: ReactNode;
}) {
  const [confirming, setConfirming] = useState(false);
  const failure = alertText(saveError) ?? alertText(testError);

  return (
    <Card withBorder padding="md">
      <Stack gap="md">
        <Title order={3}>{name}</Title>

        {children}

        {testResult !== undefined &&
          (testResult.ok ? (
            <Alert color="green" icon={<CircleCheck size={16} />}>
              {[`${name} ${testResult.version ?? ''}`.trim(), testResult.serverName].filter(Boolean).join(' · ')}
            </Alert>
          ) : (
            <Alert color="red" icon={<CircleAlert size={16} />}>
              {testResult.error ?? ''}
            </Alert>
          ))}

        {failure !== null && (
          <Alert color="red" icon={<CircleAlert size={16} />}>
            {failure}
          </Alert>
        )}

        <Group>
          <Button variant="light" loading={testing} onClick={onTest}>
            Test
          </Button>
          <Button loading={saving} onClick={onSave}>
            Save
          </Button>
          {configured && (
            <Button variant="default" onClick={() => setConfirming(true)}>
              Disconnect
            </Button>
          )}
        </Group>

        <Modal opened={confirming} onClose={() => setConfirming(false)} title={`Disconnect ${name}?`}>
          <Stack gap="md">
            <Text size="sm">{`Wondarr forgets the ${name} address and credentials and stops asking it to scan.`}</Text>

            {disconnectError !== null && (
              <Alert color="red" icon={<CircleAlert size={16} />}>
                {disconnectError.message}
              </Alert>
            )}

            <Group justify="flex-end">
              <Button variant="default" onClick={() => setConfirming(false)}>
                Cancel
              </Button>
              <Button
                color="red"
                loading={disconnecting}
                onClick={() =>
                  onDisconnect(() => {
                    setConfirming(false);
                    notifications.show({ message: `${name} disconnected`, color: 'green' });
                  })
                }
              >
                Disconnect
              </Button>
            </Group>
          </Stack>
        </Modal>
      </Stack>
    </Card>
  );
}

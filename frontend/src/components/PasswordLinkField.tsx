import { Button, CopyButton, Group, TextInput } from '@mantine/core';
import { useEffect } from 'react';
import { apiOrigin } from '../api/client';
import { useAppConfig } from '../api/context';
import { keepPage } from '../api/session';
import type { PasswordLink } from '../api/users';

/** A password link with its copy button. The server shows it once, so the page stays while this does. */
export function PasswordLinkField({ label, link }: { label: string; link: PasswordLink }) {
  const config = useAppConfig();
  const url = `${apiOrigin(config)}${link.url}`;

  useEffect(() => keepPage(), []);

  return (
    <Group gap="xs" wrap="nowrap" align="flex-end">
      <TextInput
        label={label}
        description={`Expires ${new Date(link.expiresAt).toLocaleDateString()}`}
        flex={1}
        miw={0}
        readOnly
        value={url}
        onFocus={(event) => event.currentTarget.select()}
      />
      <CopyButton value={url}>
        {({ copied, copy }) => (
          <Button variant="light" aria-label={`Copy ${label}`} onClick={copy}>
            {copied ? 'Copied' : 'Copy'}
          </Button>
        )}
      </CopyButton>
    </Group>
  );
}

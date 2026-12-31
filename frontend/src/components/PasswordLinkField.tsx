import { Button, CopyButton, Group, TextInput } from '@mantine/core';
import { useEffect } from 'react';
import { keepPage } from '../api/session';
import type { PasswordLink } from '../api/users';

/** A password link with its copy button. The server shows it once, so the page stays while this does. */
export function PasswordLinkField({ label, link }: { label: string; link: PasswordLink }) {
  // The path already holds the URL base.
  const url = new URL(link.url, window.location.origin).toString();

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

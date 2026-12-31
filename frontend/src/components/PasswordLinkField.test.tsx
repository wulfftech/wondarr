import { MantineProvider } from '@mantine/core';
import { render, screen } from '@testing-library/react';
import { expect, it } from 'vitest';
import { PasswordLinkField } from './PasswordLinkField';

it('shows the address once with a URL base, which the path already holds', () => {
  render(
    <MantineProvider env="test">
      <PasswordLinkField
        label="kid"
        link={{ url: '/wondarr/login/password?token=abc', expiresAt: '2026-01-08T00:00:00Z' }}
      />
    </MantineProvider>,
  );

  expect(screen.getByLabelText('kid')).toHaveValue(`${window.location.origin}/wondarr/login/password?token=abc`);
});

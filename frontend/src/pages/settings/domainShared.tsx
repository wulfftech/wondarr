/* eslint-disable react-refresh/only-export-components */
import { Alert, PasswordInput, TextInput } from '@mantine/core';
import { CircleAlert } from 'lucide-react';
import type { AdminLogin } from '../../api/domainSignIn';
import { FieldsError } from '../../api/errors';

/** What the domain card and its leave dialog both use. */

export const NO_ADMIN: AdminLogin = { adminUsername: '', adminPassword: '' };

export function fieldErrorsOf(...errors: (Error | null)[]): Record<string, string> {
  const fields: Record<string, string> = {};

  for (const error of errors) {
    if (error instanceof FieldsError) {
      Object.assign(fields, error.fieldErrors);
    }
  }

  return fields;
}

/** The message that belongs to no field on screen. */
export function generalError(error: Error | null, shown: string[]): string | null {
  if (error === null) {
    return null;
  }

  return error instanceof FieldsError && shown.some((field) => error.fieldErrors[field] !== undefined)
    ? null
    : error.message;
}

export function Problem({ message }: { message: string | null }) {
  return message === null ? null : (
    <Alert color="red" icon={<CircleAlert size={16} />}>
      {message}
    </Alert>
  );
}

export function AdminFields({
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
        label="Domain username"
        description="A domain admin, or an account that can manage computer accounts"
        value={value.adminUsername}
        error={errors.adminUsername}
        autoComplete="off"
        onChange={(event) => {
          onChange({ ...value, adminUsername: event.currentTarget.value });
        }}
      />
      <PasswordInput
        label="Domain password"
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

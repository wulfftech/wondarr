import { Badge, Group, Stack, Text } from '@mantine/core';
import type { ReactNode } from 'react';

/** The lines of a connection test. */
export function CheckList({ children }: { children: ReactNode }) {
  return (
    <Stack component="ul" gap={6} p={0} m={0} aria-label="Test">
      {children}
    </Stack>
  );
}

/** One line of a connection test: what was tested, and how it is. */
export function CheckRow({ label, ok, verdict }: { label: string; ok: boolean; verdict: string }) {
  return (
    <Group justify="space-between" component="li" wrap="nowrap">
      <Text size="sm">{label}</Text>
      <Badge color={ok ? 'green' : 'red'} variant="light">
        {verdict}
      </Badge>
    </Group>
  );
}

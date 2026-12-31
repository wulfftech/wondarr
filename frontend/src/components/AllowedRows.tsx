import { ActionIcon, Group, Select, Text } from '@mantine/core';
import { X } from 'lucide-react';
import type { ReactNode } from 'react';
import { ACCESS_OPTIONS, isAccessLevel, type AccessLevel } from '../api/access';

/** One name on an allowed list: its level, and a button that takes it off. */
export function AllowedRow({
  name,
  icon,
  access,
  onAccess,
  onRemove,
}: {
  name: string;
  icon?: ReactNode;
  access: AccessLevel;
  onAccess: (access: AccessLevel) => void;
  onRemove: () => void;
}) {
  return (
    <Group gap="xs" wrap="nowrap">
      {icon}
      <Text size="sm" flex={1} miw={0} truncate>
        {name}
      </Text>
      <Select
        size="xs"
        w={110}
        aria-label={`Access, ${name}`}
        data={ACCESS_OPTIONS}
        value={access}
        allowDeselect={false}
        onChange={(value) => {
          if (isAccessLevel(value)) {
            onAccess(value);
          }
        }}
      />
      <ActionIcon variant="subtle" color="gray" aria-label={`Remove ${name}`} onClick={onRemove}>
        <X size={16} />
      </ActionIcon>
    </Group>
  );
}

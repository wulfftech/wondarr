import { Button, Checkbox, Popover, Stack } from '@mantine/core';
import { Columns3 } from 'lucide-react';
import type { ColumnVisibility } from './columns';

/** The Library page's column chooser: one checkbox per column that can be hidden. */
export function ColumnsMenu({ labels, visibility }: { labels: string[]; visibility: ColumnVisibility }) {
  return (
    <Popover withinPortal position="bottom-end">
      <Popover.Target>
        <Button variant="default" leftSection={<Columns3 size={16} />}>
          Columns
        </Button>
      </Popover.Target>
      <Popover.Dropdown>
        <Stack gap="xs">
          {labels.filter(visibility.canHide).map((label) => (
            <Checkbox
              key={label}
              label={label}
              checked={visibility.isShown(label)}
              onChange={(event) => visibility.setShown(label, event.currentTarget.checked)}
            />
          ))}
        </Stack>
      </Popover.Dropdown>
    </Popover>
  );
}

import { SegmentedControl, type SegmentedControlProps } from '@mantine/core';

export type Approval = 'ask' | 'auto';

/** Whether a person's requests wait for the owner. */
export function ApprovalControl({
  value,
  onChange,
  ...props
}: { value: Approval; onChange: (value: Approval) => void } & Omit<
  SegmentedControlProps,
  'data' | 'value' | 'onChange'
>) {
  return (
    <SegmentedControl
      size="xs"
      {...props}
      value={value}
      onChange={(next) => onChange(next as Approval)}
      data={[
        { value: 'ask', label: 'Ask' },
        { value: 'auto', label: 'Auto' },
      ]}
    />
  );
}

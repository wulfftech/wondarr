import { Badge, type MantineColor } from '@mantine/core';

/** What a request reads as. The request page and the owner's queue show the same words. */
export type RequestStatus = 'requested' | 'approved' | 'searching' | 'available' | 'partial' | 'declined' | 'removed';

const LABELS: Record<RequestStatus, string> = {
  requested: 'Requested',
  approved: 'Approved',
  searching: 'Searching',
  available: 'Available',
  partial: 'Partial',
  declined: 'Declined',
  removed: 'Removed',
};

const COLOURS: Record<RequestStatus, MantineColor> = {
  requested: 'gray',
  approved: 'blue',
  searching: 'cyan',
  available: 'green',
  partial: 'yellow',
  declined: 'red',
  removed: 'gray',
};

/** Whether the count of songs with a file says something the status does not. */
// eslint-disable-next-line react-refresh/only-export-components
export function showsProgress({ status, total }: { status: RequestStatus; total: number | string }): boolean {
  return (status === 'searching' || status === 'partial') && Number(total) > 1;
}

export function RequestStatusBadge({ status }: { status: RequestStatus }) {
  return (
    <Badge color={COLOURS[status]} variant="light" flex="none">
      {LABELS[status]}
    </Badge>
  );
}

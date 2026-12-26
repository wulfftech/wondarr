import { Badge, type MantineColor } from '@mantine/core';

/** What a request reads as. The request page and the owner's queue show the same words. */
export type RequestStatus = 'requested' | 'approved' | 'searching' | 'available' | 'declined' | 'removed';

const LABELS: Record<RequestStatus, string> = {
  requested: 'Requested',
  approved: 'Approved',
  searching: 'Searching',
  available: 'Available',
  declined: 'Declined',
  removed: 'Removed',
};

const COLOURS: Record<RequestStatus, MantineColor> = {
  requested: 'gray',
  approved: 'blue',
  searching: 'cyan',
  available: 'green',
  declined: 'red',
  removed: 'gray',
};

export function RequestStatusBadge({ status }: { status: RequestStatus }) {
  return (
    <Badge color={COLOURS[status]} variant="light" flex="none">
      {LABELS[status]}
    </Badge>
  );
}

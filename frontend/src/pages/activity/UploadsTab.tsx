import { ActionIcon, Alert, Badge, Progress, Stack, Text, Title } from '@mantine/core';
import type { MantineColor } from '@mantine/core';
import { CircleAlert, X } from 'lucide-react';
import { useCancelSoulseekUpload, useSoulseekUploads, type SoulseekUploadResource } from '../../api/soulseek';
import { firstPage, type Paging } from '../../api/paging';
import { PagedTable, type PagedColumn } from '../../components/PagedTable';
import { relativeTime } from '../../components/text';
import { formatBytes } from './format';

/** Uploads: the files peers are taking from the Soulseek share, and the recent ones that finished. */

type UploadState = SoulseekUploadResource['state'];

const STATE_LABELS: Record<UploadState, string> = {
  queued: 'Queued',
  inProgress: 'In progress',
  succeeded: 'Succeeded',
  cancelled: 'Cancelled',
  failed: 'Failed',
};

const STATE_COLOURS: Record<UploadState, MantineColor> = {
  queued: 'gray',
  inProgress: 'blue',
  succeeded: 'green',
  cancelled: 'gray',
  failed: 'red',
};

/** Everything arrives in one page, so no pager and no sorting. */
const ALL_ROWS: Paging = firstPage(1000);

/** `1.2 MB/s`, or an em dash while nothing has moved. */
function formatSpeed(bytesPerSecond: number): string {
  return bytesPerSecond > 0 ? `${formatBytes(bytesPerSecond)}/s` : '—';
}

function StateBadge({ state }: { state: UploadState }) {
  return (
    <Badge color={STATE_COLOURS[state] ?? 'gray'} variant="light">
      {STATE_LABELS[state] ?? state}
    </Badge>
  );
}

function FileCell({ upload }: { upload: SoulseekUploadResource }) {
  return (
    <Stack gap={0}>
      <Text size="sm" style={{ overflowWrap: 'anywhere' }}>
        {upload.file}
      </Text>
      {upload.folder !== '' && (
        <Text size="xs" c="dimmed" style={{ overflowWrap: 'anywhere' }}>
          {upload.folder}
        </Text>
      )}
    </Stack>
  );
}

function ProgressCell({ upload }: { upload: SoulseekUploadResource }) {
  const value = Number(upload.percentComplete);
  const percent = Number.isFinite(value) ? Math.min(100, Math.max(0, Math.round(value))) : 0;

  return (
    <Stack gap={2} w={140}>
      <Progress value={percent} size="sm" aria-label={`${percent}% uploaded`} />
      <Text size="xs" c="dimmed">
        {percent}%
      </Text>
    </Stack>
  );
}

function activeColumns(onCancel: (upload: SoulseekUploadResource) => void): PagedColumn<SoulseekUploadResource>[] {
  return [
    { label: 'User', sortKey: null, width: 160, render: (upload) => upload.username },
    { label: 'File', sortKey: null, render: (upload) => <FileCell upload={upload} /> },
    { label: 'Size', sortKey: null, width: 90, render: (upload) => formatBytes(upload.size) },
    { label: 'Progress', sortKey: null, width: 160, render: (upload) => <ProgressCell upload={upload} /> },
    { label: 'Speed', sortKey: null, width: 110, render: (upload) => formatSpeed(Number(upload.averageSpeed)) },
    { label: 'Status', sortKey: null, width: 120, render: (upload) => <StateBadge state={upload.state} /> },
    {
      label: 'Cancel',
      sortKey: null,
      width: 70,
      render: (upload) => (
        <ActionIcon variant="subtle" color="red" aria-label="Cancel upload" onClick={() => onCancel(upload)}>
          <X size={16} />
        </ActionIcon>
      ),
    },
  ];
}

function finishedColumns(): PagedColumn<SoulseekUploadResource>[] {
  return [
    { label: 'User', sortKey: null, width: 160, render: (upload) => upload.username },
    { label: 'File', sortKey: null, render: (upload) => <FileCell upload={upload} /> },
    { label: 'Size', sortKey: null, width: 90, render: (upload) => formatBytes(upload.size) },
    { label: 'Status', sortKey: null, width: 120, render: (upload) => <StateBadge state={upload.state} /> },
    {
      label: 'Finished',
      sortKey: null,
      width: 140,
      render: (upload) => relativeTime(upload.endedAt ?? upload.requestedAt),
    },
  ];
}

/** The two upload tables; polls while mounted. */
export function UploadsTab() {
  const query = useSoulseekUploads();
  const cancel = useCancelSoulseekUpload();

  return (
    <Stack gap="lg">
      {cancel.error !== null && (
        <Alert color="red" icon={<CircleAlert size={16} />}>
          {cancel.error.message}
        </Alert>
      )}

      <Stack gap="xs">
        <Title order={4}>Active</Title>
        <PagedTable
          columns={activeColumns((upload) => cancel.mutate(upload))}
          rows={query.data?.active ?? []}
          totalRecords={query.data?.active.length ?? 0}
          paging={ALL_ROWS}
          onPaging={() => undefined}
          isLoading={query.isPending}
          error={query.error}
          emptyMessage="No active uploads"
          rowKey={(upload) => upload.id}
        />
      </Stack>

      <Stack gap="xs">
        <Title order={4}>Finished</Title>
        <PagedTable
          columns={finishedColumns()}
          rows={query.data?.finished ?? []}
          totalRecords={query.data?.finished.length ?? 0}
          paging={ALL_ROWS}
          onPaging={() => undefined}
          isLoading={query.isPending}
          error={query.error}
          emptyMessage="No finished uploads"
          rowKey={(upload) => upload.id}
        />
      </Stack>
    </Stack>
  );
}

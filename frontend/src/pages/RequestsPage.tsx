import { Alert, Button, Card, Group, NumberInput, Stack, Switch, Table, Tabs, Text, Title } from '@mantine/core';
import { CircleAlert } from 'lucide-react';
import { useState } from 'react';
import { useNavigate, useParams } from 'react-router';
import { firstPage } from '../api/paging';
import {
  useMusicRequests,
  useRequesters,
  useSettleRequest,
  useUpdateRequester,
  type MusicRequestResource,
  type RequesterInputResource,
  type RequesterResource,
} from '../api/requests';
import { formatAge } from '../components/age';
import { ApprovalControl } from '../components/ApprovalControl';
import { EmptyState, ErrorState, LoadingState } from '../components/DataState';
import { PagedTable, type PagedColumn } from '../components/PagedTable';
import { RequestStatusBadge } from '../components/RequestStatusBadge';
import { CoverThumb } from '../components/SongCells';

/** The owner's side of the request page (ADR-0015): what waits, what was settled, and who may ask. */

/** The highest weekly limit the API takes. */
const MAX_WEEKLY_SONGS = 500;

const KIND_LABELS: Record<MusicRequestResource['kind'], string> = { song: 'Song', album: 'Album', artist: 'Artist' };

function kindText(request: MusicRequestResource): string {
  const count = Number(request.songCount);

  return request.kind === 'song'
    ? KIND_LABELS.song
    : `${KIND_LABELS[request.kind]} · ${String(count)} ${count === 1 ? 'song' : 'songs'}`;
}

/** The columns both lists share. */
const COMMON_COLUMNS: PagedColumn<MusicRequestResource>[] = [
  {
    label: 'Request',
    sortKey: null,
    render: (request) => (
      <Group gap="sm" wrap="nowrap">
        <CoverThumb url={request.coverUrl} />
        <Stack gap={0}>
          <Text size="sm" fw={500}>
            {request.title}
          </Text>
          {request.artist !== null && (
            <Text size="xs" c="dimmed">
              {request.artist}
            </Text>
          )}
          {request.message !== null && (
            <Text size="xs" c="red">
              {request.message}
            </Text>
          )}
        </Stack>
      </Group>
    ),
  },
  { label: 'Type', sortKey: null, width: 150, render: kindText },
  { label: 'Requester', sortKey: null, width: 150, render: (request) => request.requesterName },
  { label: 'Age', sortKey: null, width: 80, render: (request) => formatAge(request.createdAt) },
];

function RequestList({ pending }: { pending: boolean }) {
  const [paging, setPaging] = useState(() => firstPage());
  const query = useMusicRequests(paging, pending);
  const settle = useSettleRequest();
  const settling = settle.isPending ? settle.variables.id : null;

  const columns: PagedColumn<MusicRequestResource>[] = [
    ...COMMON_COLUMNS,
    pending
      ? {
          label: 'Actions',
          sortKey: null,
          width: 180,
          render: (request) => {
            const id = Number(request.id);

            return (
              <Group gap="xs" wrap="nowrap">
                <Button
                  size="compact-sm"
                  aria-label={`Approve ${request.title}`}
                  loading={settling === id && settle.variables?.approve === true}
                  disabled={settling === id}
                  onClick={() => settle.mutate({ id, approve: true })}
                >
                  Approve
                </Button>
                <Button
                  size="compact-sm"
                  variant="default"
                  aria-label={`Decline ${request.title}`}
                  loading={settling === id && settle.variables?.approve === false}
                  disabled={settling === id}
                  onClick={() => settle.mutate({ id, approve: false })}
                >
                  Decline
                </Button>
              </Group>
            );
          },
        }
      : {
          label: 'Status',
          sortKey: null,
          width: 180,
          render: (request) => (
            <Group gap="xs" wrap="nowrap">
              <RequestStatusBadge status={request.status} />
              {request.status === 'searching' && Number(request.total) > 1 && (
                <Text size="xs" c="dimmed">
                  {String(request.have)} / {String(request.total)}
                </Text>
              )}
            </Group>
          ),
        },
  ];

  return (
    <Stack gap="md">
      {settle.error !== null && (
        <Alert color="red" icon={<CircleAlert size={16} />}>
          {settle.error.message}
        </Alert>
      )}

      <PagedTable
        columns={columns}
        rows={query.data?.records ?? []}
        totalRecords={Number(query.data?.totalRecords ?? 0)}
        paging={paging}
        onPaging={setPaging}
        isLoading={query.isPending}
        error={query.error}
        emptyMessage="No requests"
        rowKey={(request) => String(request.id)}
      />
    </Stack>
  );
}

/** The weekly limit, saved when the field is left or Enter is pressed. */
function LimitInput({ requester, onSave }: { requester: RequesterResource; onSave: (limit: number) => void }) {
  const stored = Number(requester.weeklySongLimit);
  // `null` while nothing is typed: the field then follows what is stored.
  const [draft, setDraft] = useState<number | string | null>(null);

  const save = () => {
    setDraft(null);

    if (draft !== null && draft !== '' && Number(draft) !== stored) {
      onSave(Number(draft));
    }
  };

  return (
    <NumberInput
      size="xs"
      w={84}
      min={0}
      max={MAX_WEEKLY_SONGS}
      allowDecimal={false}
      clampBehavior="strict"
      aria-label={`Songs per week, ${requester.name}`}
      value={draft ?? stored}
      onChange={setDraft}
      onBlur={save}
      onKeyDown={(event) => {
        if (event.key === 'Enter') {
          save();
        }
      }}
    />
  );
}

function RequesterRow({
  requester,
  onSave,
}: {
  requester: RequesterResource;
  onSave: (change: Partial<RequesterInputResource>) => void;
}) {
  return (
    <Table.Tr>
      <Table.Td>
        <Text size="sm" fw={500}>
          {requester.name}
        </Text>
      </Table.Td>
      <Table.Td>
        <ApprovalControl
          aria-label={`Approval, ${requester.name}`}
          value={requester.approval}
          onChange={(approval) => onSave({ approval })}
        />
      </Table.Td>
      <Table.Td>
        <LimitInput requester={requester} onSave={(weeklySongLimit) => onSave({ weeklySongLimit })} />
      </Table.Td>
      <Table.Td>{String(requester.songsThisWeek)}</Table.Td>
      <Table.Td>{formatAge(requester.lastSeenAt)}</Table.Td>
      <Table.Td>
        <Switch
          aria-label={`Access, ${requester.name}`}
          checked={requester.enabled}
          onChange={(event) => onSave({ enabled: event.currentTarget.checked })}
        />
      </Table.Td>
    </Table.Tr>
  );
}

function RequestersTab() {
  const requesters = useRequesters();
  const update = useUpdateRequester();

  if (requesters.isPending) {
    return <LoadingState />;
  }

  if (requesters.error !== null) {
    return <ErrorState message={requesters.error.message} />;
  }

  if (requesters.data.length === 0) {
    return <EmptyState message="No requesters" />;
  }

  // The row shows what is being saved, so a switch never jumps back while the save is on its way.
  const saving = update.isPending ? update.variables : null;

  return (
    <Stack gap="md">
      {update.error !== null && (
        <Alert color="red" icon={<CircleAlert size={16} />}>
          {update.error.message}
        </Alert>
      )}

      <Card withBorder padding="md">
        <Table.ScrollContainer minWidth={720}>
          <Table verticalSpacing="xs">
            <Table.Thead>
              <Table.Tr>
                <Table.Th>Requester</Table.Th>
                <Table.Th w={150}>Approval</Table.Th>
                <Table.Th w={150}>Songs per week</Table.Th>
                <Table.Th w={110}>This week</Table.Th>
                <Table.Th w={110}>Last seen</Table.Th>
                <Table.Th w={90}>Access</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {requesters.data.map((stored) => {
                const id = Number(stored.id);
                const requester = saving?.id === id ? { ...stored, ...saving.input } : stored;

                return (
                  <RequesterRow
                    key={id}
                    requester={requester}
                    onSave={(change) =>
                      update.mutate({
                        id,
                        input: {
                          approval: requester.approval,
                          weeklySongLimit: Number(requester.weeklySongLimit),
                          enabled: requester.enabled,
                          ...change,
                        },
                      })
                    }
                  />
                );
              })}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      </Card>
    </Stack>
  );
}

export function RequestsPage() {
  const { tab } = useParams();
  const navigate = useNavigate();
  const active = tab === 'history' || tab === 'requesters' ? tab : 'pending';

  return (
    <Stack gap="lg">
      <Title order={2}>Requests</Title>

      <Tabs
        value={active}
        keepMounted={false}
        onChange={(value) => {
          void navigate(`/requests/${value ?? 'pending'}`);
        }}
      >
        <Tabs.List>
          <Tabs.Tab value="pending">Pending</Tabs.Tab>
          <Tabs.Tab value="history">History</Tabs.Tab>
          <Tabs.Tab value="requesters">Requesters</Tabs.Tab>
        </Tabs.List>

        <Tabs.Panel value="pending" pt="md">
          <RequestList pending />
        </Tabs.Panel>

        <Tabs.Panel value="history" pt="md">
          <RequestList pending={false} />
        </Tabs.Panel>

        <Tabs.Panel value="requesters" pt="md">
          <RequestersTab />
        </Tabs.Panel>
      </Tabs>
    </Stack>
  );
}

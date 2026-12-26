import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { MusicRequestResource, RequesterResource, RequestSettingsResource } from '../api/requests';
import { HEALTH_ENTRIES, LIBRARIES, paged, QUALITY_PROFILES, SYSTEM_STATUS } from '../test/fixtures';
import { installFetch, jsonResponse, renderApp, resetLocation } from '../test/helpers';

const REQUEST: MusicRequestResource = {
  id: 7,
  kind: 'album',
  title: 'Glasshouse',
  artist: 'The Tin Meridians',
  coverUrl: null,
  songCount: 11,
  requesterName: 'User 1',
  status: 'requested',
  have: 0,
  total: 0,
  message: null,
  createdAt: new Date().toISOString(),
};

const REQUESTER: RequesterResource = {
  id: 3,
  name: 'User 1',
  approval: 'ask',
  weeklySongLimit: 20,
  songsThisWeek: 8,
  enabled: true,
  lastSeenAt: null,
};

const SETTINGS: RequestSettingsResource = {
  enabled: false,
  qualityProfileId: null,
  libraryId: null,
  newRequesterApproval: 'ask',
  newRequesterWeeklySongLimit: 20,
};

let enabled: boolean;
let pending: MusicRequestResource[];
let refuse: Response | null;

/** Every write the page made: the method, the path and the parsed body. */
const writes: { method: string; path: string; body: unknown }[] = [];

function open(path: string): void {
  resetLocation(path);
  installFetch((url) => {
    if (url.includes('/api/v1/system/status')) return jsonResponse(SYSTEM_STATUS);
    if (url.includes('/api/v1/health')) return jsonResponse(HEALTH_ENTRIES);
    if (url.includes('/api/v1/qualityprofile')) return jsonResponse(QUALITY_PROFILES);
    if (url.includes('/api/v1/library')) return jsonResponse(LIBRARIES);
    if (url.includes('/api/v1/request/status')) return jsonResponse({ enabled, pending: pending.length });
    if (url.includes('/api/v1/request/settings')) return refuse ?? jsonResponse(SETTINGS);
    if (url.includes('/approve') || url.includes('/decline')) {
      pending = [];

      return new Response(null, { status: 204 });
    }
    if (url.includes('/api/v1/requester/')) return refuse ?? jsonResponse(REQUESTER);
    if (url.includes('/api/v1/requester')) return jsonResponse([REQUESTER]);
    if (url.includes('/api/v1/request')) {
      return jsonResponse(
        paged(
          url.includes('pending=true')
            ? pending
            : [{ ...REQUEST, id: 8, status: 'searching', have: 3, total: 11, message: '1 song could not be added' }],
        ),
      );
    }

    return new Response('not found', { status: 404 });
  });

  const mocked = globalThis.fetch;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (input instanceof Request && input.method !== 'GET') {
        const text = await input.clone().text();
        writes.push({
          method: input.method,
          path: new URL(input.url).pathname,
          body: text === '' ? null : (JSON.parse(text) as unknown),
        });
      }

      return mocked(input, init);
    }),
  );
  renderApp();
}

beforeEach(() => {
  enabled = true;
  pending = [REQUEST];
  refuse = null;
  writes.length = 0;
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('RequestsPage', () => {
  it('lists what waits, with the count in the navigation, and approves it', async () => {
    open('/requests');
    const user = userEvent.setup();

    expect(await screen.findByText('Album · 11 songs')).toBeInTheDocument();
    expect(screen.getByLabelText('1 pending request')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Approve Glasshouse' }));

    expect(await screen.findByText('No requests')).toBeInTheDocument();
    expect(writes).toEqual([{ method: 'POST', path: '/api/v1/request/7/approve', body: null }]);
    await waitFor(() => expect(screen.queryByLabelText('1 pending request')).not.toBeInTheDocument());
  });

  it('declines', async () => {
    open('/requests');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Decline Glasshouse' }));

    await waitFor(() => expect(writes.map((write) => write.path)).toEqual(['/api/v1/request/7/decline']));
  });

  it('shows settled requests with their progress and what failed', async () => {
    open('/requests/history');

    expect(await screen.findByText('Searching')).toBeInTheDocument();
    expect(screen.getByText('3 / 11')).toBeInTheDocument();
    expect(screen.getByText('1 song could not be added')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Approve/ })).not.toBeInTheDocument();
  });

  it('saves a requesters approval, limit and access one at a time', async () => {
    open('/requests/requesters');
    const user = userEvent.setup();
    const approval = await screen.findByRole('radiogroup', { name: 'Approval, User 1' });

    await user.click(within(approval).getByText('Auto'));
    await waitFor(() => expect(writes).toHaveLength(1));

    const limit = screen.getByRole('textbox', { name: 'Songs per week, User 1' });
    await user.clear(limit);
    await user.type(limit, '35{Enter}');
    await waitFor(() => expect(writes).toHaveLength(2));

    await user.click(screen.getByRole('switch', { name: 'Access, User 1' }));
    await waitFor(() => expect(writes).toHaveLength(3));

    expect(writes.map((write) => write.body)).toEqual([
      { approval: 'auto', weeklySongLimit: 20, enabled: true },
      { approval: 'ask', weeklySongLimit: 35, enabled: true },
      { approval: 'ask', weeklySongLimit: 20, enabled: false },
    ]);
  });

  it('is not in the navigation while the page is off', async () => {
    enabled = false;
    open('/system/status');

    expect(await screen.findByRole('link', { name: 'Activity' })).toBeInTheDocument();
    await waitFor(() =>
      expect(
        vi
          .mocked(globalThis.fetch)
          .mock.calls.some(([input]) => input instanceof Request && input.url.includes('request/status')),
      ).toBe(true),
    );
    expect(screen.queryByRole('link', { name: /Requests/ })).not.toBeInTheDocument();
  });
});

describe('RequestSettingsPage', () => {
  it('shows the defaults and saves what was changed', async () => {
    open('/settings/requests');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('switch', { name: 'Request page' }));
    await user.click(screen.getByText('Auto'));
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() =>
      expect(writes).toEqual([
        {
          method: 'PUT',
          path: '/api/v1/request/settings',
          body: { ...SETTINGS, enabled: true, newRequesterApproval: 'auto' },
        },
      ]),
    );
  });

  it('puts a refusal beside its field', async () => {
    open('/settings/requests');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('switch', { name: 'Request page' }));
    refuse = jsonResponse({ errors: { enabled: ['Select a Plex server in Settings → Plex first.'] } }, 400);
    await user.click(screen.getByRole('button', { name: 'Save' }));

    expect(await screen.findByText('Select a Plex server in Settings → Plex first.')).toBeInTheDocument();
  });
});

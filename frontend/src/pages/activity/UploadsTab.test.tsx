import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { HEALTH_ENTRIES, paged, QUALITY_DEFINITIONS, SOULSEEK_UPLOADS, SYSTEM_STATUS } from '../../test/fixtures';
import { installFetch, jsonResponse, renderApp, resetLocation, type FetchMock } from '../../test/helpers';

beforeEach(() => {
  resetLocation('/activity/uploads');
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

function install({
  sharing = true,
  uploads = SOULSEEK_UPLOADS,
}: { sharing?: boolean; uploads?: typeof SOULSEEK_UPLOADS } = {}): FetchMock {
  return installFetch((url, init) => {
    if (url.includes('/api/v1/system/status')) {
      return jsonResponse(SYSTEM_STATUS);
    }

    if (url.includes('/api/v1/health')) {
      return jsonResponse(HEALTH_ENTRIES);
    }

    if (url.includes('/api/v1/qualitydefinition')) {
      return jsonResponse(QUALITY_DEFINITIONS);
    }

    if (url.includes('/api/v1/soulseek/settings')) {
      return jsonResponse({ shareLibrary: sharing });
    }

    if (url.includes('/api/v1/soulseek/uploads') && init?.method === 'DELETE') {
      return new Response(null, { status: 204 });
    }

    if (url.includes('/api/v1/soulseek/uploads')) {
      return jsonResponse(uploads);
    }

    if (url.includes('/api/v1/queue')) {
      return jsonResponse(paged([]));
    }

    return new Response('not found', { status: 404 });
  });
}

describe('UploadsTab', () => {
  it('lists the active uploads with their progress, speed and status', async () => {
    install();

    renderApp();

    expect(await screen.findByRole('tab', { name: 'Uploads', selected: true })).toBeInTheDocument();

    const row = (await screen.findByText('Teardrop.flac')).closest('tr');
    expect(row).not.toBeNull();
    expect(within(row as HTMLElement).getByText('alice')).toBeInTheDocument();
    expect(within(row as HTMLElement).getByText('Mezzanine')).toBeInTheDocument();
    expect(within(row as HTMLElement).getByText('30 MB')).toBeInTheDocument();
    expect(within(row as HTMLElement).getByText('42%')).toBeInTheDocument();
    expect(within(row as HTMLElement).getByText('2 MB/s')).toBeInTheDocument();
    expect(within(row as HTMLElement).getByText('In progress')).toBeInTheDocument();

    const queued = screen.getByText('Angel.flac').closest('tr') as HTMLElement;
    expect(within(queued).getByText('Queued')).toBeInTheDocument();
  });

  it('lists the finished uploads without a cancel action', async () => {
    install();

    renderApp();

    const row = (await screen.findByText('Inertia Creeps.flac')).closest('tr') as HTMLElement;
    expect(within(row).getByText('carol')).toBeInTheDocument();
    expect(within(row).getByText('Succeeded')).toBeInTheDocument();
    expect(within(row).queryByRole('button', { name: 'Cancel upload' })).not.toBeInTheDocument();
    expect(screen.getAllByRole('button', { name: 'Cancel upload' })).toHaveLength(2);
  });

  it('shows the empty labels when nothing is uploading', async () => {
    install({ uploads: { active: [], finished: [] } });

    renderApp();

    expect(await screen.findByText('No active uploads')).toBeInTheDocument();
    expect(screen.getByText('No finished uploads')).toBeInTheDocument();
  });

  it('cancels an upload with a DELETE and no confirmation', async () => {
    const user = userEvent.setup();
    const mock = install();

    renderApp();

    const row = (await screen.findByText('Teardrop.flac')).closest('tr') as HTMLElement;
    await user.click(within(row).getByRole('button', { name: 'Cancel upload' }));

    await waitFor(() => {
      expect(
        mock.calls.some(
          (call) =>
            call.init?.method === 'DELETE' &&
            call.url.includes('/api/v1/soulseek/uploads/alice/2f1c4a44-1de0-4a54-8a2a-6f1d2f4a6b0c'),
        ),
      ).toBe(true);
    });
  });

  it('hides the tab while sharing is off', async () => {
    resetLocation('/activity/queue');
    install({ sharing: false });

    renderApp();

    expect(await screen.findByRole('tab', { name: 'Blocklist' })).toBeInTheDocument();
    await screen.findByText('Nothing is downloading.');
    expect(screen.queryByRole('tab', { name: 'Uploads' })).not.toBeInTheDocument();
  });

  it('falls back to the queue on the uploads route while sharing is off', async () => {
    install({ sharing: false });

    renderApp();

    expect(await screen.findByRole('tab', { name: 'Queue', selected: true })).toBeInTheDocument();
  });

  it('polls every three seconds while the tab is shown', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const mock = install();

    renderApp();

    await screen.findByText('Teardrop.flac');

    const uploadCalls = () =>
      mock.calls.filter((call) => call.url.includes('/api/v1/soulseek/uploads') && call.init?.method !== 'DELETE')
        .length;
    const before = uploadCalls();

    await act(async () => {
      await vi.advanceTimersByTimeAsync(3100);
    });

    expect(uploadCalls()).toBeGreaterThan(before);
  });
});

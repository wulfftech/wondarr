import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  HEALTH_ENTRIES,
  LIBRARIES,
  MEDIA_SERVERS_CONFIGURED,
  MEDIA_SERVERS_EMPTY,
  SYSTEM_STATUS,
} from '../../test/fixtures';
import { installFetch, jsonResponse, renderApp, resetLocation, type FetchMock } from '../../test/helpers';

const TEST_OK = {
  ok: true,
  serverName: 'Home Jellyfin',
  version: '12.4',
  error: null,
  unmatchedLibraries: [],
};

interface Routes {
  state?: unknown;
  test?: () => Response;
  save?: () => Response;
  disconnect?: () => Response;
}

function install(routes: Routes = {}): FetchMock {
  return installFetch((url, init) => {
    const method = init?.method ?? 'GET';

    if (url.includes('/api/v1/system/status')) {
      return jsonResponse(SYSTEM_STATUS);
    }

    if (url.includes('/api/v1/health')) {
      return jsonResponse(HEALTH_ENTRIES);
    }

    if (url.includes('/api/v1/library')) {
      return jsonResponse(LIBRARIES);
    }

    if (url.endsWith('/api/v1/mediaserver/jellyfin/test')) {
      return routes.test?.() ?? jsonResponse(TEST_OK);
    }

    if (url.endsWith('/api/v1/mediaserver/jellyfin')) {
      if (method === 'DELETE') {
        return routes.disconnect?.() ?? new Response(null, { status: 204 });
      }

      return routes.save?.() ?? jsonResponse(MEDIA_SERVERS_CONFIGURED.jellyfin);
    }

    if (url.endsWith('/api/v1/mediaserver')) {
      return jsonResponse(routes.state ?? MEDIA_SERVERS_CONFIGURED);
    }

    return new Response('not found', { status: 404 });
  });
}

/** The JSON body of the one request a test is asking about; the generated client keeps it on the Request. */
async function bodyOf(method: string, suffix: string): Promise<unknown> {
  for (const [input, init] of vi.mocked(globalThis.fetch).mock.calls) {
    const request = input instanceof Request ? input : new Request(input, init);

    if (request.method === method && request.url.endsWith(suffix)) {
      return JSON.parse(await request.clone().text());
    }
  }

  return undefined;
}

beforeEach(() => {
  resetLocation('/settings/jellyfin');
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('JellyfinSettingsPage', () => {
  it('shows the stored connection with the key masked and a field per library', async () => {
    install();

    renderApp();

    expect(await screen.findByLabelText('URL')).toHaveValue('http://jellyfin:8096');
    expect(screen.getByLabelText('API key')).toHaveValue('');
    expect(screen.getByLabelText('API key')).toHaveAttribute('placeholder', '********');
    expect(screen.getByText('Library folder in Jellyfin')).toBeInTheDocument();
    expect(screen.getByLabelText('Music')).toHaveValue('/media/music');
    expect(screen.getByRole('button', { name: 'Disconnect' })).toBeInTheDocument();
  });

  it('shows the placeholders and no Disconnect when nothing is connected', async () => {
    install({ state: MEDIA_SERVERS_EMPTY });

    renderApp();

    expect(await screen.findByPlaceholderText('http://jellyfin:8096')).toHaveValue('');
    expect(screen.getByPlaceholderText('/data/music')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Disconnect' })).not.toBeInTheDocument();
  });

  it('shows an error when the connection cannot be read', async () => {
    installFetch((url) => {
      if (url.endsWith('/api/v1/mediaserver')) {
        return jsonResponse({ detail: 'Boom' }, 500);
      }

      return url.includes('/api/v1/library') ? jsonResponse(LIBRARIES) : jsonResponse({});
    });

    renderApp();

    expect(await screen.findByText('Boom')).toBeInTheDocument();
  });

  it('saves with the mask when the key was left alone', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    await user.clear(await screen.findByLabelText('Music'));
    await user.type(screen.getByLabelText('Music'), '/mnt/music');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(async () => expect(await bodyOf('PUT', '/api/v1/mediaserver/jellyfin')).toBeDefined());
    expect(await bodyOf('PUT', '/api/v1/mediaserver/jellyfin')).toEqual({
      url: 'http://jellyfin:8096',
      apiKey: '********',
      paths: [{ libraryId: 1, path: '/mnt/music' }],
    });
  });

  it('asks for the key again after the address changes and sends the new one', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    const url = await screen.findByLabelText('URL');

    await user.clear(url);
    await user.type(url, 'http://other:8096');

    expect(await screen.findByLabelText('API key *')).not.toHaveAttribute('placeholder');
    expect(screen.getByText('Enter it again: the address changed.')).toBeInTheDocument();

    await user.type(screen.getByLabelText('API key *'), 'new-key');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(async () => expect(await bodyOf('PUT', '/api/v1/mediaserver/jellyfin')).toBeDefined());
    expect(await bodyOf('PUT', '/api/v1/mediaserver/jellyfin')).toMatchObject({
      url: 'http://other:8096',
      apiKey: 'new-key',
    });
  });

  it('shows a refused field on its input', async () => {
    install({
      save: () =>
        jsonResponse(
          { title: 'One or more validation errors occurred.', errors: { url: ['Enter the server address'] } },
          400,
        ),
    });
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Save' }));

    expect(await screen.findByText('Enter the server address')).toBeInTheDocument();
  });

  it('reports a working connection as a status', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Test' }));

    expect(await screen.findByText('Jellyfin 12.4 · Home Jellyfin')).toBeInTheDocument();
  });

  it('reports a failed test with the API error', async () => {
    install({
      test: () =>
        jsonResponse({
          ok: false,
          serverName: null,
          version: null,
          error: 'Jellyfin refused the API key.',
          unmatchedLibraries: [],
        }),
    });
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Test' }));

    expect(await screen.findByText('Jellyfin refused the API key.')).toBeInTheDocument();
  });

  it('marks a library Jellyfin has no folder for', async () => {
    install({
      test: () =>
        jsonResponse({
          ...TEST_OK,
          unmatchedLibraries: [{ libraryId: 1, name: 'Music', path: '/media/music' }],
        }),
    });
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Test' }));

    expect(await screen.findByText('Jellyfin has no library at /media/music')).toBeInTheDocument();
  });

  it('disconnects only after the confirm', async () => {
    const mock = install();
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Disconnect' }));

    expect(await screen.findByText('Disconnect Jellyfin?')).toBeInTheDocument();
    expect(mock.calls.some((call) => call.init?.method === 'DELETE')).toBe(false);

    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Disconnect' }));

    await waitFor(() => expect(mock.calls.some((call) => call.init?.method === 'DELETE')).toBe(true));
  });
});

import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { HEALTH_ENTRIES, MEDIA_SERVERS_CONFIGURED, MEDIA_SERVERS_EMPTY, SYSTEM_STATUS } from '../../test/fixtures';
import { installFetch, jsonResponse, renderApp, resetLocation, type FetchMock } from '../../test/helpers';

const TEST_OK = { ok: true, serverName: 'Home Navidrome', version: '0.55.1', error: null, unmatchedLibraries: [] };

interface Routes {
  state?: unknown;
  test?: () => Response;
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

    if (url.endsWith('/api/v1/mediaserver/navidrome/test')) {
      return routes.test?.() ?? jsonResponse(TEST_OK);
    }

    if (url.endsWith('/api/v1/mediaserver/navidrome')) {
      return method === 'DELETE'
        ? new Response(null, { status: 204 })
        : jsonResponse(MEDIA_SERVERS_CONFIGURED.navidrome);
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
  resetLocation('/settings/navidrome');
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('NavidromeSettingsPage', () => {
  it('shows the stored connection with the password masked', async () => {
    install();

    renderApp();

    expect(await screen.findByLabelText('URL')).toHaveValue('http://navidrome:4533');
    expect(screen.getByLabelText('Username')).toHaveValue('wondarr');
    expect(screen.getByLabelText('Password')).toHaveValue('');
    expect(screen.getByLabelText('Password')).toHaveAttribute('placeholder', '********');
  });

  it('shows the placeholder and no Disconnect when nothing is connected', async () => {
    install({ state: MEDIA_SERVERS_EMPTY });

    renderApp();

    expect(await screen.findByPlaceholderText('http://navidrome:4533')).toHaveValue('');
    expect(screen.queryByRole('button', { name: 'Disconnect' })).not.toBeInTheDocument();
  });

  it('saves with the mask when the password was left alone', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    const username = await screen.findByLabelText('Username');

    await user.clear(username);
    await user.type(username, 'someone');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(async () => expect(await bodyOf('PUT', '/api/v1/mediaserver/navidrome')).toBeDefined());
    expect(await bodyOf('PUT', '/api/v1/mediaserver/navidrome')).toEqual({
      url: 'http://navidrome:4533',
      username: 'someone',
      password: '********',
    });
  });

  it('asks for the password again after the address changes', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    const url = await screen.findByLabelText('URL');

    await user.clear(url);
    await user.type(url, 'http://other:4533');

    expect(await screen.findByLabelText('Password *')).toBeInTheDocument();

    await user.type(screen.getByLabelText('Password *'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(async () => expect(await bodyOf('PUT', '/api/v1/mediaserver/navidrome')).toBeDefined());
    expect(await bodyOf('PUT', '/api/v1/mediaserver/navidrome')).toMatchObject({
      url: 'http://other:4533',
      password: 'secret',
    });
  });

  it('reports a working and a failed test', async () => {
    let ok = true;
    install({
      test: () =>
        ok
          ? jsonResponse(TEST_OK)
          : jsonResponse({
              ok: false,
              serverName: null,
              version: null,
              error: 'Wrong password.',
              unmatchedLibraries: [],
            }),
    });
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Test' }));
    expect(await screen.findByText('Navidrome 0.55.1 · Home Navidrome')).toBeInTheDocument();

    ok = false;
    await user.click(screen.getByRole('button', { name: 'Test' }));
    expect(await screen.findByText('Wrong password.')).toBeInTheDocument();
  });

  it('disconnects only after the confirm', async () => {
    const mock = install();
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Disconnect' }));
    expect(await screen.findByText('Disconnect Navidrome?')).toBeInTheDocument();
    expect(mock.calls.some((call) => call.init?.method === 'DELETE')).toBe(false);

    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Disconnect' }));

    await waitFor(() => expect(mock.calls.some((call) => call.init?.method === 'DELETE')).toBe(true));
  });
});

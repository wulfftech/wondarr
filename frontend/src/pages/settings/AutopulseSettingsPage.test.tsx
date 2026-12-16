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
  serverName: null,
  version: null,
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

    if (url.endsWith('/api/v1/mediaserver/autopulse/test')) {
      return routes.test?.() ?? jsonResponse(TEST_OK);
    }

    if (url.endsWith('/api/v1/mediaserver/autopulse')) {
      if (method === 'DELETE') {
        return routes.disconnect?.() ?? new Response(null, { status: 204 });
      }

      return routes.save?.() ?? jsonResponse(MEDIA_SERVERS_CONFIGURED.autopulse);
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
  resetLocation('/settings/autopulse');
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('AutopulseSettingsPage', () => {
  it('is a tab after Navidrome', async () => {
    install();

    renderApp();

    await screen.findByLabelText('URL');

    const labels = screen.getAllByRole('radio').map((radio) => radio.getAttribute('value'));

    expect(labels.indexOf('autopulse')).toBe(labels.indexOf('navidrome') + 1);
    expect(screen.getByRole('radio', { name: 'autopulse' })).toBeChecked();
  });

  it('shows the stored connection with the password masked and a field per library', async () => {
    install();

    renderApp();

    expect(await screen.findByLabelText('URL')).toHaveValue('http://autopulse:2875');
    expect(screen.getByLabelText('Username')).toHaveValue('admin');
    expect(screen.getByLabelText('Password')).toHaveValue('');
    expect(screen.getByLabelText('Password')).toHaveAttribute('placeholder', '********');
    expect(screen.getByLabelText('Trigger')).toHaveValue('wondarr');
    expect(screen.getByText('Library folder in autopulse')).toBeInTheDocument();
    expect(screen.getByLabelText('Music')).toHaveValue('/media/music');
    expect(screen.getByRole('button', { name: 'Disconnect' })).toBeInTheDocument();
  });

  it('shows the placeholders and no Disconnect when nothing is connected', async () => {
    install({ state: MEDIA_SERVERS_EMPTY });

    renderApp();

    expect(await screen.findByPlaceholderText('http://autopulse:2875')).toHaveValue('');
    expect(screen.getByLabelText('Trigger')).toHaveAttribute('placeholder', 'wondarr');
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

  it('saves with the mask when the password was left alone', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    await user.clear(await screen.findByLabelText('Music'));
    await user.type(screen.getByLabelText('Music'), '/mnt/music');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(async () => expect(await bodyOf('PUT', '/api/v1/mediaserver/autopulse')).toBeDefined());
    expect(await bodyOf('PUT', '/api/v1/mediaserver/autopulse')).toEqual({
      url: 'http://autopulse:2875',
      username: 'admin',
      password: '********',
      trigger: 'wondarr',
      paths: [{ libraryId: 1, path: '/mnt/music' }],
    });
  });

  it('asks for the password again after the address changes and sends the new one', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    const url = await screen.findByLabelText('URL');

    await user.clear(url);
    await user.type(url, 'http://other:2875');

    expect(await screen.findByLabelText('Password *')).not.toHaveAttribute('placeholder');
    expect(screen.getByText('Enter it again: the address changed.')).toBeInTheDocument();

    await user.type(screen.getByLabelText('Password *'), 'new-pass');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(async () => expect(await bodyOf('PUT', '/api/v1/mediaserver/autopulse')).toBeDefined());
    expect(await bodyOf('PUT', '/api/v1/mediaserver/autopulse')).toMatchObject({
      url: 'http://other:2875',
      password: 'new-pass',
    });
  });

  it('sends the typed login, trigger and paths for a new connection', async () => {
    install({ state: MEDIA_SERVERS_EMPTY });
    const user = userEvent.setup();

    renderApp();

    await user.type(await screen.findByLabelText('URL'), ' http://autopulse:2875 ');
    await user.type(screen.getByLabelText('Username'), 'admin');
    await user.type(screen.getByLabelText('Password'), 'secret-pass');
    await user.type(screen.getByLabelText('Trigger'), 'music');
    await user.type(screen.getByLabelText('Music'), '/media/music');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(async () => expect(await bodyOf('PUT', '/api/v1/mediaserver/autopulse')).toBeDefined());
    expect(await bodyOf('PUT', '/api/v1/mediaserver/autopulse')).toEqual({
      url: 'http://autopulse:2875',
      username: 'admin',
      password: 'secret-pass',
      trigger: 'music',
      paths: [{ libraryId: 1, path: '/media/music' }],
    });
  });

  it('shows a refused field on its input', async () => {
    install({
      save: () =>
        jsonResponse(
          {
            title: 'One or more validation errors occurred.',
            errors: { trigger: ['Use letters, digits, - and _ only'] },
          },
          400,
        ),
    });
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Save' }));

    expect(await screen.findByText('Use letters, digits, - and _ only')).toBeInTheDocument();
  });

  it('reports a working connection as a status and tests what the form holds', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Test' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('autopulse');
    expect(await bodyOf('POST', '/api/v1/mediaserver/autopulse/test')).toMatchObject({
      url: 'http://autopulse:2875',
      trigger: 'wondarr',
      password: '********',
    });
  });

  it('reports a failed test with the API error', async () => {
    install({
      test: () =>
        jsonResponse({
          ok: false,
          serverName: null,
          version: null,
          error: 'autopulse has no trigger named wondarr',
          unmatchedLibraries: [],
        }),
    });
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Test' }));

    expect(await screen.findByText('autopulse has no trigger named wondarr')).toBeInTheDocument();
  });

  it('disconnects only after the confirm', async () => {
    const mock = install();
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Disconnect' }));

    expect(await screen.findByText('Disconnect autopulse?')).toBeInTheDocument();
    expect(mock.calls.some((call) => call.init?.method === 'DELETE')).toBe(false);

    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Disconnect' }));

    await waitFor(() => expect(mock.calls.some((call) => call.init?.method === 'DELETE')).toBe(true));
  });
});

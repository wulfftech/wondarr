import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { CurrentUser } from '../api/bootstrap';
import { loadAppConfig } from '../api/bootstrap';
import { ARTISTS, LIBRARIES, LIBRARY_SONGS, paged, QUALITY_DEFINITIONS, QUALITY_PROFILES } from './fixtures';
import { createTestConfig, installFetch, jsonResponse, renderApp, resetLocation, type FetchMock } from './helpers';

/** What each access level is shown, and what it never asks the server for. */

const READ: CurrentUser = { id: 3, name: 'kid', access: 'read', source: 'local', hasPassword: true };
const MANAGE: CurrentUser = { id: 2, name: 'sam', access: 'manage', source: 'domain', hasPassword: false };

/** The paths a Read user's screens may call (USERS-01). */
const READ_PATHS = [
  /\/api\/v1\/song(\/\d+(\/(details|lyrics))?)?$/,
  /\/api\/v1\/artist(\/poster)?$/,
  /\/api\/v1\/library$/,
  /\/api\/v1\/quality(profile|definition)$/,
  /\/api\/v1\/tag$/,
  /\/api\/v1\/customfilter$/,
  /\/api\/v1\/myrequest(\/(me|search|\d+))?$/,
  /\/api\/v1\/auth\/user$/,
  /\/api\/v1\/event(\/|$)/,
  /\/signalr\//,
];

const SONG = { ...LIBRARY_SONGS[0], tags: [], file: null, hasFile: false, musicVideo: null };

/** What `myrequest/me` answers with. */
let mayRequest: number;

beforeEach(() => {
  resetLocation('/library');
  localStorage.clear();
  mayRequest = 200;
  Element.prototype.scrollIntoView = vi.fn();
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function install(): FetchMock {
  return installFetch((url) => {
    const path = new URL(url, 'http://localhost').pathname;

    if (path === '/api/v1/myrequest/me') {
      return mayRequest === 200 ? jsonResponse({ songsLeft: 5 }) : jsonResponse({ title: 'Off' }, mayRequest);
    }

    if (path === '/api/v1/myrequest') {
      return jsonResponse([]);
    }

    if (path === '/api/v1/myrequest/search') {
      return jsonResponse([]);
    }

    if (path === '/api/v1/song') {
      return jsonResponse(paged([SONG]));
    }

    if (path === `/api/v1/song/${String(SONG.id)}`) {
      return jsonResponse(SONG);
    }

    if (path === `/api/v1/song/${String(SONG.id)}/details`) {
      return jsonResponse({ releases: [], musicBrainz: null, deezer: null, lastFm: null });
    }

    if (path === '/api/v1/qualityprofile') {
      return jsonResponse(QUALITY_PROFILES);
    }

    if (path === '/api/v1/qualitydefinition') {
      return jsonResponse(QUALITY_DEFINITIONS);
    }

    if (path === '/api/v1/library') {
      return jsonResponse(LIBRARIES);
    }

    if (path === '/api/v1/artist') {
      return jsonResponse(ARTISTS);
    }

    if (path === '/api/v1/tag') {
      return jsonResponse([]);
    }

    if (path === '/api/v1/customfilter') {
      return jsonResponse([{ id: 1, type: 'library', label: 'Missing', filters: [{ key: 'file', value: 'missing' }] }]);
    }

    return new Response('not found', { status: 404 });
  });
}

/** The API calls made that a Read session would be refused. */
function refused(mock: FetchMock): string[] {
  return mock.calls
    .map((call) => new URL(call.url, 'http://localhost').pathname)
    .filter((path) => path.startsWith('/api/') && !READ_PATHS.some((allowed) => allowed.test(path)));
}

function menu(): string[] {
  const nav = document.querySelector('nav') as HTMLElement;

  return within(nav)
    .getAllByRole('link', { hidden: true })
    .map((link) => link.textContent ?? '');
}

describe('a Read user', () => {
  const config = () => createTestConfig({ apiKey: null, user: READ });

  it('has the library and Request in the menu, and asks for nothing it may not', async () => {
    const mock = install();
    renderApp(config());

    expect(await screen.findByRole('link', { name: 'Request' })).toBeInTheDocument();
    expect(menu()).toEqual(['Library', 'Request']);
    expect(screen.queryByText('System')).not.toBeInTheDocument();
    expect(refused(mock)).toEqual([]);
  });

  it('sees the library without anything that changes it', async () => {
    const user = userEvent.setup();
    const mock = install();
    renderApp(config());

    expect(await screen.findByRole('link', { name: SONG.title })).toBeInTheDocument();
    expect(screen.queryByRole('checkbox', { name: /Select/ })).not.toBeInTheDocument();
    expect(screen.queryByRole('switch', { name: `${SONG.title} monitored` })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: `Actions for ${SONG.title}` })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: `Search for ${SONG.title}` })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Add songs' })).not.toBeInTheDocument();

    // A saved view can be applied, not saved or deleted.
    await user.click(screen.getByRole('button', { name: 'Views' }));
    expect(screen.getByRole('menuitem', { name: 'Missing' })).toBeInTheDocument();
    expect(screen.queryByRole('menuitem', { name: 'Save view…' })).not.toBeInTheDocument();
    expect(refused(mock)).toEqual([]);
  });

  it('sees a song without its actions, history or queue', async () => {
    resetLocation(`/song/${String(SONG.id)}?tab=history`);
    const mock = install();
    renderApp(config());

    expect(await screen.findByRole('heading', { name: SONG.title })).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: 'File' })).toHaveAttribute('aria-selected', 'true');
    expect(screen.getByRole('button', { name: 'Preview' })).toBeInTheDocument();

    for (const name of ['Search', 'Interactive search', 'Change album…', 'Convert…', 'Delete', 'Search for a file']) {
      expect(screen.queryByRole('button', { name })).not.toBeInTheDocument();
    }

    expect(screen.queryByRole('switch', { name: 'Monitored' })).not.toBeInTheDocument();
    expect(screen.queryByRole('tab', { name: 'History' })).not.toBeInTheDocument();
    expect(screen.queryByRole('tab', { name: 'Queue & blocklist' })).not.toBeInTheDocument();
    expect(refused(mock)).toEqual([]);
  });

  it.each(['/add', '/wanted', '/activity', '/requests', '/settings/users', '/system/backup'])(
    'is sent from %s to the library',
    async (path) => {
      resetLocation(path);
      const mock = install();
      renderApp(config());

      expect(await screen.findByRole('heading', { name: 'Library' })).toBeInTheDocument();
      expect(window.location.pathname).toBe('/library');
      expect(refused(mock)).toEqual([]);
    },
  );

  it('asks for music inside the app, through its own calls', async () => {
    resetLocation('/request-music');
    const user = userEvent.setup();
    const mock = install();
    renderApp(config());

    await user.type(await screen.findByRole('searchbox', { name: 'Search' }), 'glass{Enter}');

    expect(await screen.findByText('No matches')).toBeInTheDocument();
    expect(screen.getByText('5 songs left this week')).toBeInTheDocument();

    await user.click(screen.getByRole('tab', { name: 'My requests' }));
    expect(await screen.findByText('No requests')).toBeInTheDocument();
    expect(mock.calls.map((call) => call.url)).toEqual(
      expect.arrayContaining([
        expect.stringMatching(/\/api\/v1\/myrequest\/search\?kind=song&term=glass$/),
        expect.stringMatching(/\/api\/v1\/myrequest$/),
      ]),
    );
    expect(refused(mock)).toEqual([]);
  });

  it.each([404, 403])('has no Request when the server answers %i', async (status) => {
    mayRequest = status;
    resetLocation('/request-music');
    install();
    renderApp(config());

    expect(await screen.findByRole('heading', { name: 'Library' })).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: 'Request' })).not.toBeInTheDocument();
  });
});

describe('a Manage user', () => {
  const config = () => createTestConfig({ apiKey: null, user: MANAGE });

  it('has everything but Settings and System, and no health or update calls', async () => {
    const mock = install();
    renderApp(config());

    expect(await screen.findByRole('button', { name: 'Add songs' })).toBeInTheDocument();
    expect(menu()).toEqual(['Library', 'Add songs', 'Wanted', 'Discover', 'Match', 'Activity']);
    expect(screen.queryByText('System')).not.toBeInTheDocument();
    expect(mock.calls.some((call) => /\/api\/v1\/(health|update)/.test(call.url))).toBe(false);
    expect(mock.calls.some((call) => call.url.includes('/api/v1/request/status'))).toBe(true);
  });

  it.each(['/settings', '/system/status'])('is sent from %s to the library', async (path) => {
    resetLocation(path);
    install();
    renderApp(config());

    await waitFor(() => expect(window.location.pathname).toBe('/library'));
  });
});

describe('the account menu', () => {
  it('names the person and their level, and offers the way out', async () => {
    const user = userEvent.setup();
    install();
    renderApp(createTestConfig({ apiKey: null, user: MANAGE }));

    await user.click(await screen.findByRole('button', { name: 'Account' }));

    expect(screen.getByText('sam')).toBeInTheDocument();
    expect(screen.getByText('Manage')).toBeInTheDocument();
    expect(screen.getByRole('menuitem', { name: 'Sign out' })).toHaveAttribute('href', 'logout');
    expect(screen.queryByRole('menuitem', { name: 'Change password' })).not.toBeInTheDocument();
  });

  it('shows the new name once a merge or leaving the domain changed it', async () => {
    const user = userEvent.setup();
    installFetch((url) =>
      url.endsWith('/initialize.json')
        ? jsonResponse({ ...createTestConfig(), user: { ...MANAGE, name: 'LAB\\sam' } })
        : jsonResponse([]),
    );
    renderApp(createTestConfig({ apiKey: null, user: MANAGE }));

    await user.click(await screen.findByRole('button', { name: 'Account' }));

    expect(await screen.findByText('LAB\\sam')).toBeInTheDocument();
    expect(screen.queryByText('sam')).not.toBeInTheDocument();
  });

  it('has no way out without an account', async () => {
    const user = userEvent.setup();
    install();
    renderApp(
      createTestConfig({ user: { id: null, name: null, access: 'admin', source: 'none', hasPassword: false } }),
    );

    await user.click(await screen.findByRole('button', { name: 'Account' }));

    expect(screen.queryByRole('menuitem', { name: 'Sign out' })).not.toBeInTheDocument();
  });

  it('changes the password under the same username', async () => {
    const user = userEvent.setup();
    let saved: unknown = null;
    installFetch(async (url, init) => {
      if (url.endsWith('/api/v1/auth/user')) {
        if (init?.method === 'PUT') {
          const input = vi.mocked(fetch).mock.calls.at(-1)?.[0] as Request;
          saved = await input.clone().json();

          return new Response(null, { status: 204 });
        }

        return jsonResponse({ configured: true, username: 'kid' });
      }

      return jsonResponse([]);
    });
    renderApp(createTestConfig({ apiKey: null, user: READ }));

    await user.click(await screen.findByRole('button', { name: 'Account' }));
    await user.click(screen.getByRole('menuitem', { name: 'Change password' }));
    await user.type(await screen.findByLabelText('New password'), 'correct horse');
    await user.type(screen.getByLabelText('Confirm password'), 'correct horse');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(saved).toEqual({ username: 'kid', password: 'correct horse' }));
  });
});

describe('initialize.json', () => {
  const payload = {
    apiRoot: '/api/v1',
    clientToken: 'token',
    urlBase: '',
    instanceName: 'Wondarr',
    version: '1',
  };

  it('reads who is signed in; only an Admin gets a key', async () => {
    const config = await loadAppConfig(() => Promise.resolve(jsonResponse({ ...payload, user: READ })));

    expect(config.user).toEqual(READ);
    expect(config.apiKey).toBeNull();
  });

  it('refuses a payload without a level', async () => {
    await expect(loadAppConfig(() => Promise.resolve(jsonResponse(payload)))).rejects.toThrow('"user"');
  });
});

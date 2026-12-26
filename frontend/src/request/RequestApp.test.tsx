import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { installFetch, jsonResponse, type FetchMock } from '../test/helpers';
import type { OwnRequest, SearchResult } from './api';
import { RequestRoot } from './RequestRoot';

function result(overrides: Partial<SearchResult>): SearchResult {
  return {
    kind: 'song',
    source: 'musicbrainz',
    id: 'a',
    title: 'Glasshouse',
    artist: 'The Tin Meridians',
    coverUrl: null,
    durationMs: 228_000,
    year: '2019',
    type: null,
    versions: [],
    deezerId: null,
    isrc: null,
    status: null,
    ...overrides,
  };
}

const OWN: OwnRequest = {
  id: 7,
  kind: 'song',
  title: 'Low Water',
  artist: 'Marlow & the Slow Tide',
  coverUrl: null,
  status: 'requested',
  have: 0,
  total: 0,
  createdAt: new Date().toISOString(),
};

interface Server {
  signedIn: boolean;
  check: string;
  results: SearchResult[];
  own: OwnRequest[];
  left: number | null;
  create: () => Response;
}

let server: Server;

/** The bodies of the writes, which openapi-less `fetch` calls carry on `init`. */
function sent(mock: FetchMock, method: string, path: string): unknown[] {
  return mock.calls
    .filter((call) => call.init?.method === method && call.url.includes(path))
    .map((call) => (typeof call.init?.body === 'string' ? (JSON.parse(call.init.body) as unknown) : null));
}

function open(): FetchMock {
  const mock = installFetch((url, init) => {
    const path = url.split('/api/')[1] ?? '';

    if (path.startsWith('signin/check')) {
      const status = server.check;
      server.signedIn ||= status === 'signedIn';

      return jsonResponse({ status });
    }

    if (path === 'signin') {
      return jsonResponse({ title: 'Plex is unavailable', detail: 'Plex did not answer. Try again.' }, 502);
    }

    if (path === 'signout') {
      server.signedIn = false;

      return new Response(null, { status: 204 });
    }

    if (!server.signedIn) {
      return new Response(null, { status: 401 });
    }

    if (path === 'me') {
      return jsonResponse({ songsLeft: server.left });
    }

    if (path.startsWith('search')) {
      const kind = new URLSearchParams(path.split('?')[1]).get('kind');

      return jsonResponse(server.results.filter((entry) => entry.kind === kind));
    }

    if (path.startsWith('requests') && init?.method === 'DELETE') {
      server.own = [];

      return new Response(null, { status: 204 });
    }

    if (path === 'requests' && init?.method === 'POST') {
      return server.create();
    }

    return path === 'requests' ? jsonResponse(server.own) : new Response(null, { status: 404 });
  });

  render(<RequestRoot env="test" />);

  return mock;
}

async function search(term: string) {
  const user = userEvent.setup();
  await user.type(await screen.findByRole('searchbox', { name: 'Search' }), term);
  await user.click(screen.getByRole('button', { name: 'Search' }));

  return user;
}

beforeEach(() => {
  server = {
    signedIn: true,
    check: 'expired',
    results: [],
    own: [],
    left: 12,
    create: () => jsonResponse({ status: 'requested' }),
  };
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('RequestApp', () => {
  it('shows only the sign-in without a session, and says when Plex does not answer', async () => {
    server.signedIn = false;
    open();
    const user = userEvent.setup();

    await user.click(await screen.findByRole('button', { name: 'Sign in with Plex' }));

    expect(await screen.findByText('Plex did not answer. Try again.')).toBeInTheDocument();
    expect(screen.queryByRole('tab')).not.toBeInTheDocument();
  });

  it('opens the page when the sign-in this browser started has gone through', async () => {
    server.signedIn = false;
    server.check = 'signedIn';
    open();

    expect(await screen.findByRole('tab', { name: 'My requests' })).toBeInTheDocument();
  });

  it('says when a Plex account is refused', async () => {
    server.signedIn = false;
    server.check = 'refused';
    open();

    expect(await screen.findByText('This Plex account has no access')).toBeInTheDocument();
  });

  it('requests a song by its id alone and shows what became of it', async () => {
    server.results = [
      result({ versions: ['live'] }),
      result({ id: 'b', title: 'Held', year: '2008', status: 'available' }),
    ];
    const mock = open();
    const user = await search('glasshouse');

    expect(await screen.findByText('3:48 · 2019')).toBeInTheDocument();
    expect(screen.getByText('Live')).toBeInTheDocument();
    expect(screen.getByText('Available')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Request Held' })).not.toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Request Glasshouse' }));

    expect(await screen.findByText('Requested')).toBeInTheDocument();
    expect(sent(mock, 'POST', 'api/requests')).toEqual([{ kind: 'song', source: 'musicbrainz', id: 'a' }]);
    expect(mock.calls.filter((call) => call.url.includes('api/search'))).toHaveLength(1);
  });

  it('shows the numbers when a request is over the limit, and keeps the button', async () => {
    server.results = [result({ kind: 'album', type: 'Album' })];
    server.create = () => jsonResponse({ detail: '17 songs, 12 left this week' }, 409);
    open();
    const user = await search('glasshouse');
    await user.click(screen.getByText('Albums'));
    await user.click(await screen.findByRole('button', { name: 'Request Glasshouse' }));

    expect(await screen.findByText('17 songs, 12 left this week')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Request Glasshouse' })).toBeEnabled();
  });

  it('offers an artist as their ten most played songs', async () => {
    server.results = [result({ kind: 'artist', source: 'deezer', id: '9', title: 'Velvet Abacus', artist: null })];
    const mock = open();
    const user = await search('velvet');
    await user.click(screen.getByText('Artists'));

    expect(await screen.findByText('10 most played songs')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Request Velvet Abacus' }));
    await waitFor(() =>
      expect(sent(mock, 'POST', 'api/requests')).toEqual([{ kind: 'artist', source: 'deezer', id: '9' }]),
    );
  });

  it('lists the requests with their progress and takes back only a waiting one', async () => {
    server.own = [
      OWN,
      { ...OWN, id: 8, kind: 'artist', title: 'Velvet Abacus', artist: null, status: 'searching', have: 7, total: 10 },
    ];
    const mock = open();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('tab', { name: 'My requests' }));

    const panel = await screen.findByRole('tabpanel', { name: 'My requests' });
    expect(await within(panel).findByText('7 / 10')).toBeInTheDocument();
    expect(within(panel).queryByRole('button', { name: 'Cancel Velvet Abacus' })).not.toBeInTheDocument();

    await user.click(within(panel).getByRole('button', { name: 'Cancel Low Water' }));

    expect(await within(panel).findByText('No requests')).toBeInTheDocument();
    expect(sent(mock, 'DELETE', 'api/requests/7')).toHaveLength(1);
  });

  it('shows a request some songs are missing from as partial, with the numbers', async () => {
    server.own = [
      { ...OWN, kind: 'artist', title: 'Velvet Abacus', artist: null, status: 'partial', have: 7, total: 10 },
    ];
    open();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('tab', { name: 'My requests' }));

    expect(await screen.findByText('Partial')).toBeInTheDocument();
    expect(screen.getByText('7 / 10')).toBeInTheDocument();
    expect(screen.queryByText('Available')).not.toBeInTheDocument();
  });

  it.each([
    [12, '12 songs left this week'],
    [1, '1 song left this week'],
  ])('shows what is left of the week: %s', async (left, text) => {
    server.left = left;
    open();

    expect(await screen.findByText(text)).toBeInTheDocument();
  });

  it('shows no count without a limit', async () => {
    server.left = null;
    open();

    await screen.findByRole('tab', { name: 'Search' });
    expect(screen.queryByText(/left this week/)).not.toBeInTheDocument();
  });

  it('goes back to the sign-in on signing out, and when the session ends on its own', async () => {
    open();
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Sign out' }));
    expect(await screen.findByRole('button', { name: 'Sign in with Plex' })).toBeInTheDocument();

    cleanup();
    server.signedIn = true;
    open();
    await screen.findByRole('tab', { name: 'Search' });
    server.signedIn = false;
    await search('anything');
    expect(await screen.findByRole('button', { name: 'Sign in with Plex' })).toBeInTheDocument();
  });
});

describe('the request bundle', () => {
  it('imports nothing of the main app that knows the API key', () => {
    const files = import.meta.glob<string>('../**/*.{ts,tsx}', { query: '?raw', import: 'default', eager: true });
    const seen = new Set<string>();
    const waiting = ['./main.tsx'];

    for (let file = waiting.pop(); file !== undefined; file = waiting.pop()) {
      if (seen.has(file)) {
        continue;
      }

      seen.add(file);

      // A type is gone from the bundle, so only what is imported as code counts.
      for (const [, specifier] of files[file].matchAll(/^import (?!type )[^;]*?from '(\.[^']+)';/gm)) {
        // Resolved against a made-up address, so `./` and `../` both come out as the glob spells them.
        const path = new URL(specifier, new URL(file, 'http://src/request/')).pathname;
        const base = path.startsWith('/request/') ? `./${path.slice('/request/'.length)}` : `..${path}`;
        const found = [base, `${base}.ts`, `${base}.tsx`].find((candidate) => candidate in files);

        if (found !== undefined) {
          waiting.push(found);
        }
      }
    }

    const folders = [...seen].map((file) => (file.startsWith('./') ? 'request' : file.split('/')[1]));
    expect(seen.size).toBeGreaterThan(5);
    expect(new Set(folders)).toEqual(new Set(['request', 'components', 'theme']));
  });
});

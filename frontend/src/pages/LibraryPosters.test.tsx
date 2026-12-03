import { screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  ARTISTS,
  HEALTH_ENTRIES,
  LIBRARIES,
  LIBRARY_SONGS,
  paged,
  QUALITY_DEFINITIONS,
  QUALITY_PROFILES,
  SYSTEM_STATUS,
} from '../test/fixtures';
import { installFetch, jsonResponse, renderApp, resetLocation } from '../test/helpers';

/** The Library page's poster view, the view switch and Group by artist. */

const VIEW_KEY = 'wondarr.library.view';
const GROUP_KEY = 'wondarr.library.groupByArtist';
const LOCAL_KEY = 'wondarr.library.preferLocalArt';

const POSTERS = [
  { id: 7, name: 'Daft Punk', songCount: 3, missingCount: 1 },
  { id: 8, name: 'Aphex Twin', songCount: 1, missingCount: 0 },
];

/** Three songs for the list: two by one artist, then one by another, as a grouped list arrives. */
const GROUPED_SONGS = [
  { ...LIBRARY_SONGS[0], id: 12, title: 'Song A', primaryArtistId: 7, primaryArtistName: 'Daft Punk' },
  { ...LIBRARY_SONGS[0], id: 13, title: 'Song B', primaryArtistId: 7, primaryArtistName: 'Daft Punk' },
  { ...LIBRARY_SONGS[0], id: 14, title: 'Song C', primaryArtistId: 8, primaryArtistName: 'Aphex Twin' },
];

beforeEach(() => {
  resetLocation('/library');
  localStorage.clear();
  // jsdom has no object URLs.
  URL.createObjectURL = vi.fn(() => 'blob:picture');
  URL.revokeObjectURL = vi.fn();
  // jsdom has no scrollIntoView, which Mantine's combobox and menu call as they open.
  Element.prototype.scrollIntoView = vi.fn();
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

interface InstallOptions {
  posters?: unknown[];
  /** How many artists the server says match in total, when that is more than the page. */
  posterTotal?: number;
  posterResponse?: () => Response | Promise<Response>;
  /** The saved Library views. */
  views?: unknown[];
}

/** The route table: the shell, the shared lists, the posters and the paged songs. */
function install(options: InstallOptions = {}): void {
  installFetch((url) => {
    if (url.includes('/api/v1/artist/poster')) {
      const posters = options.posters ?? POSTERS;

      return (
        options.posterResponse?.() ??
        jsonResponse({ ...paged(posters), pageSize: 24, totalRecords: options.posterTotal ?? posters.length })
      );
    }

    if (url.includes('/api/v1/qualityprofile')) {
      return jsonResponse(QUALITY_PROFILES);
    }

    if (url.includes('/api/v1/qualitydefinition')) {
      return jsonResponse(QUALITY_DEFINITIONS);
    }

    if (url.includes('/api/v1/tag')) {
      return jsonResponse([]);
    }

    if (url.includes('/api/v1/customfilter')) {
      return jsonResponse(options.views ?? []);
    }

    if (url.includes('/api/v1/system/status')) {
      return jsonResponse(SYSTEM_STATUS);
    }

    if (url.includes('/api/v1/health')) {
      return jsonResponse(HEALTH_ENTRIES);
    }

    if (/\/api\/v1\/artist\/\d+\/image/.test(url)) {
      return url.includes('/artist/8/') ? new Response('', { status: 404 }) : new Response('picture');
    }

    if (url.includes('/api/v1/artist')) {
      return jsonResponse(ARTISTS);
    }

    if (url.includes('/api/v1/library')) {
      return jsonResponse(LIBRARIES);
    }

    if (url.includes('/api/v1/song')) {
      return jsonResponse(paged(GROUPED_SONGS));
    }

    return new Response('not found', { status: 404 });
  });
}

/** The URLs the page asked for, parsed, newest last. */
function requests(path: string): URL[] {
  return vi
    .mocked(globalThis.fetch)
    .mock.calls.map(([input]) => new URL(input instanceof Request ? input.url : String(input)))
    .filter((url) => url.pathname.endsWith(path));
}

/** The pictures the page asked for, newest last. */
function pictureRequests(): string[] {
  return vi
    .mocked(globalThis.fetch)
    .mock.calls.map(([input]) => (input instanceof Request ? input.url : String(input)))
    .filter((url) => /\/api\/v1\/artist\/\d+\/image/.test(url));
}

describe('LibraryPage posters', () => {
  it('shows the list until the Posters switch is used, then one card per artist', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    expect(await screen.findByRole('link', { name: 'Song A' })).toBeInTheDocument();
    expect(requests('/api/v1/artist/poster')).toHaveLength(0);

    await user.click(screen.getByRole('radio', { name: 'Posters' }));

    expect(await screen.findByRole('button', { name: 'Daft Punk, 3 songs, 1 missing' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Aphex Twin, 1 song, 0 missing' })).toBeInTheDocument();
    expect(screen.getByText('2 there, 1 missing')).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: 'Song A' })).not.toBeInTheDocument();
    expect(requests('/api/v1/artist/poster')[0]?.searchParams.get('pageSize')).toBe('24');
  });

  it('remembers the view for the next visit', async () => {
    install();
    const user = userEvent.setup();

    const first = renderApp();

    await user.click(await screen.findByRole('radio', { name: 'Posters' }));
    await screen.findByRole('button', { name: /^Daft Punk/ });
    expect(localStorage.getItem(VIEW_KEY)).toBe('posters');

    first.unmount();
    resetLocation('/library');
    renderApp();

    expect(await screen.findByRole('button', { name: /^Daft Punk/ })).toBeInTheDocument();
    expect(screen.getByRole('radio', { name: 'Posters' })).toBeChecked();
  });

  it('keeps working when the browser will not let it read or write its storage', async () => {
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new Error('blocked');
    });
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new Error('blocked');
    });
    install();
    const user = userEvent.setup();

    renderApp();

    expect(await screen.findByRole('link', { name: 'Song A' })).toBeInTheDocument();

    await user.click(screen.getByRole('radio', { name: 'Posters' }));

    expect(await screen.findByRole('button', { name: /^Daft Punk/ })).toBeInTheDocument();
  });

  it('keeps the filter bar and hides the column chooser in the posters', async () => {
    localStorage.setItem(VIEW_KEY, 'posters');
    install();

    renderApp();

    await screen.findByRole('button', { name: /^Daft Punk/ });

    expect(screen.getByLabelText('Search')).toBeInTheDocument();
    expect(screen.getAllByLabelText('Artist').length).toBeGreaterThan(0);
    expect(screen.queryByRole('button', { name: 'Columns' })).not.toBeInTheDocument();
    expect(screen.queryByLabelText('Group by artist')).not.toBeInTheDocument();
    expect(screen.queryByLabelText('Select all on this page')).not.toBeInTheDocument();
  });

  it('sends the filters to the posters too', async () => {
    resetLocation('/library?hasFile=false&term=daft');
    localStorage.setItem(VIEW_KEY, 'posters');
    install();

    renderApp();

    await screen.findByRole('button', { name: /^Daft Punk/ });

    const query = requests('/api/v1/artist/poster').at(-1)?.searchParams;

    expect(query?.get('hasFile')).toBe('false');
    expect(query?.get('term')).toBe('daft');
  });

  it('opens the list filtered to the artist when a card is chosen, and Back returns to the posters', async () => {
    localStorage.setItem(VIEW_KEY, 'posters');
    install();
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('button', { name: /^Daft Punk/ }));

    expect(await screen.findByRole('link', { name: 'Song A' })).toBeInTheDocument();
    expect(window.location.search).toContain('artistId=7');
    expect(requests('/api/v1/song').at(-1)?.searchParams.get('artistId')).toBe('7');
    // The artist filter shows who it is.
    expect(
      screen.getAllByLabelText('Artist').some((element) => (element as HTMLInputElement).value === 'Daft Punk'),
    ).toBe(true);
    // The remembered choice stays the posters for the next visit.
    expect(localStorage.getItem(VIEW_KEY)).toBe('posters');

    window.history.back();

    expect(await screen.findByRole('button', { name: /^Daft Punk/ })).toBeInTheDocument();
    expect(window.location.search).not.toContain('artistId');
    expect(screen.queryByRole('link', { name: 'Song A' })).not.toBeInTheDocument();
  });

  it('returns to the same poster page, and the same saved view, when Back leaves the artist’s list', async () => {
    localStorage.setItem(VIEW_KEY, 'posters');
    install({
      posterTotal: 100,
      views: [
        { id: 5, type: 'library', label: 'Quiet rock', filters: [{ key: 'monitored', value: 'false', type: 'equal' }] },
      ],
    });
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Views' }));
    await user.click(await screen.findByRole('menuitem', { name: 'Quiet rock' }));
    await user.click(await screen.findByRole('button', { name: '3' }));
    await waitFor(() => expect(requests('/api/v1/artist/poster').at(-1)?.searchParams.get('page')).toBe('3'));

    await user.click(await screen.findByRole('button', { name: /^Daft Punk/ }));
    await screen.findByRole('link', { name: 'Song A' });
    // The artist filter is not the saved view any more.
    expect(screen.queryByRole('button', { name: 'Quiet rock' })).not.toBeInTheDocument();

    window.history.back();

    await screen.findByRole('button', { name: /^Daft Punk/ });
    expect(screen.getByRole('button', { name: 'Quiet rock' })).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole('button', { name: '3' })).toHaveAttribute('data-active', 'true'));

    const last = requests('/api/v1/artist/poster').at(-1)?.searchParams;

    expect(last?.get('page')).toBe('3');
    expect(last?.get('monitored')).toBe('false');
  });

  it('keeps the other filters when a card is chosen', async () => {
    resetLocation('/library?hasFile=false');
    localStorage.setItem(VIEW_KEY, 'posters');
    install();
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('button', { name: /^Daft Punk/ }));
    await screen.findByRole('link', { name: 'Song A' });

    const query = requests('/api/v1/song').at(-1)?.searchParams;

    expect(query?.get('artistId')).toBe('7');
    expect(query?.get('hasFile')).toBe('false');
  });

  describe('pictures', () => {
    it('loads each card’s picture, preferring local art by default', async () => {
      install();
      localStorage.setItem(VIEW_KEY, 'posters');

      renderApp();

      await screen.findByRole('button', { name: /^Daft Punk/ });

      await waitFor(() => expect(document.querySelectorAll('img[src="blob:picture"]')).toHaveLength(1));
      expect(pictureRequests()[0]).toContain('/api/v1/artist/7/image?preferLocal=true');
    });

    it('shows a placeholder for an artist without a picture', async () => {
      install();
      localStorage.setItem(VIEW_KEY, 'posters');

      renderApp();

      await screen.findByRole('button', { name: /^Daft Punk/ });

      expect(await screen.findAllByTestId('poster-placeholder')).toHaveLength(1);
    });

    it('asks for the other order, and remembers it, when Prefer local covers is switched off', async () => {
      install();
      localStorage.setItem(VIEW_KEY, 'posters');
      const user = userEvent.setup();

      renderApp();

      const checkbox = await screen.findByRole('checkbox', { name: 'Prefer local covers' });

      expect(checkbox).toBeChecked();

      await user.click(checkbox);

      await waitFor(() => expect(pictureRequests().at(-1)).toContain('preferLocal=false'));
      expect(localStorage.getItem(LOCAL_KEY)).toBe('0');
    });

    it('starts unchecked when the choice was remembered off', async () => {
      install();
      localStorage.setItem(VIEW_KEY, 'posters');
      localStorage.setItem(LOCAL_KEY, '0');

      renderApp();

      expect(await screen.findByRole('checkbox', { name: 'Prefer local covers' })).not.toBeChecked();
      await waitFor(() => expect(pictureRequests().at(-1)).toContain('preferLocal=false'));
    });
  });

  describe('states', () => {
    it('says so when no artist matches', async () => {
      install({ posters: [] });
      localStorage.setItem(VIEW_KEY, 'posters');

      renderApp();

      expect(await screen.findByText('No artists in the library match these filters.')).toBeInTheDocument();
    });

    it('shows the error when the request fails', async () => {
      install({ posterResponse: () => new Response('boom', { status: 500 }) });
      localStorage.setItem(VIEW_KEY, 'posters');

      renderApp();

      expect(await screen.findByText('The artist posters request failed.')).toBeInTheDocument();
    });

    it('shows loading while the first page is on its way', async () => {
      install({ posterResponse: () => new Promise<Response>(() => undefined) });
      localStorage.setItem(VIEW_KEY, 'posters');

      renderApp();

      expect(await screen.findByText('Loading…')).toBeInTheDocument();
    });

    it('pages the grid', async () => {
      install({ posters: POSTERS, posterTotal: 50 });
      localStorage.setItem(VIEW_KEY, 'posters');
      const user = userEvent.setup();

      renderApp();

      await user.click(await screen.findByRole('button', { name: '2' }));

      await waitFor(() => expect(requests('/api/v1/artist/poster').at(-1)?.searchParams.get('page')).toBe('2'));
    });
  });
});

describe('LibraryPage group by artist', () => {
  it('asks the server to group and puts a heading above each artist’s songs', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    await screen.findByRole('link', { name: 'Song A' });
    expect(requests('/api/v1/song').at(-1)?.searchParams.has('groupByArtist')).toBe(false);
    expect(document.querySelectorAll('[data-group-heading]')).toHaveLength(0);

    await user.click(screen.getByLabelText('Group by artist'));

    await waitFor(() => expect(requests('/api/v1/song').at(-1)?.searchParams.get('groupByArtist')).toBe('true'));

    const headings = [...document.querySelectorAll('[data-group-heading]')].map((row) => row.textContent);

    // One at the top of the page and one where the artist changes, none between Song A and Song B.
    expect(headings).toEqual(['Daft Punk', 'Aphex Twin']);
    expect(localStorage.getItem(GROUP_KEY)).toBe('1');
  });

  it('starts grouped when that was remembered', async () => {
    localStorage.setItem(GROUP_KEY, '1');
    install();

    renderApp();

    await screen.findByRole('link', { name: 'Song A' });

    expect(screen.getByLabelText('Group by artist')).toBeChecked();
    expect(document.querySelectorAll('[data-group-heading]')).toHaveLength(2);
  });

  it('still selects a range of songs across a heading, and still sorts', async () => {
    localStorage.setItem(GROUP_KEY, '1');
    install();
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByLabelText('Select Song A'));
    await user.keyboard('{Shift>}');
    await user.click(screen.getByLabelText('Select Song C'));
    await user.keyboard('{/Shift}');

    expect(screen.getByText('3 selected')).toBeInTheDocument();
    expect(screen.getByLabelText('Select Song B')).toBeChecked();

    await user.click(screen.getByRole('button', { name: /^Title/ }));

    await waitFor(() => expect(requests('/api/v1/song').at(-1)?.searchParams.get('sortKey')).toBe('title'));
    expect(requests('/api/v1/song').at(-1)?.searchParams.get('groupByArtist')).toBe('true');
  });
});

import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent, { type UserEvent } from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  COMPACT_PLAN,
  HEALTH_ENTRIES,
  LIBRARIES,
  PLEX_SECTIONS,
  PLEX_STATE_SIGNED_IN,
  PLEX_STATE_SIGNED_OUT,
  SYSTEM_STATUS,
} from '../../test/fixtures';
import { installFetch, jsonResponse, renderApp, resetLocation, type FetchMock } from '../../test/helpers';

beforeEach(() => {
  resetLocation('/settings/library');
  // jsdom has no scrollIntoView, which Mantine's combobox calls as its dropdown opens.
  Element.prototype.scrollIntoView = vi.fn();
});

afterEach(() => {
  vi.unstubAllGlobals();
});

/**
 * Opens a Mantine Select by the label on its input and hands back the listbox it is showing. jsdom
 * reports the dropdown as `display: none`, so its options are read by text rather than by role.
 */
async function openSelect(user: UserEvent, label: string): Promise<HTMLElement> {
  // The label names both the input and the listbox, so the input is picked out by its tag.
  const input = screen.getByLabelText(label, { selector: 'input' });

  await user.click(input);

  const listbox = document.getElementById(input.getAttribute('aria-controls') ?? '');

  if (listbox === null) {
    throw new Error(`the ${label} dropdown did not open`);
  }

  return listbox;
}

/** Opens a Mantine Select and picks one of its options by label. */
async function pickOption(user: UserEvent, label: string, option: string): Promise<void> {
  const listbox = await openSelect(user, label);

  await user.click(within(listbox).getByText(option));
}

/**
 * What the mocked `fetch` actually received. The generated client calls `fetch(request)`, so the
 * method and the body live on that `Request`, not on the second argument the shared helper records.
 */
function sent(): { url: string; method: string; body: Promise<string> }[] {
  return vi.mocked(globalThis.fetch).mock.calls.map(([input, init]) => {
    const request = input instanceof Request ? input : new Request(input, init);

    return { url: request.url, method: request.method, body: request.clone().text() };
  });
}

function install(
  preview: () => Response = () => jsonResponse({ path: 'Music/Wondarr - Get Lucky.m4a', errors: [] }),
  options: {
    library?: unknown;
    libraries?: unknown[];
    create?: () => Response;
    remove?: () => Response;
    confirm?: () => Response;
    plexState?: unknown;
  } = {},
): FetchMock {
  const libraries = options.libraries ?? [options.library ?? LIBRARIES[0]];
  const plexState = options.plexState ?? PLEX_STATE_SIGNED_OUT;

  return installFetch((url, init) => {
    if (url.includes('/api/v1/system/status')) {
      return jsonResponse(SYSTEM_STATUS);
    }

    if (url.includes('/api/v1/health')) {
      return jsonResponse(HEALTH_ENTRIES);
    }

    if (url.includes('/preview')) {
      return preview();
    }

    if (url.includes('/api/v1/plex/sections')) {
      return jsonResponse(PLEX_SECTIONS);
    }

    if (url.endsWith('/api/v1/plex')) {
      return jsonResponse(plexState);
    }

    if (url.includes('/compact')) {
      return jsonResponse(COMPACT_PLAN);
    }

    if (url.includes('/api/v1/command')) {
      return jsonResponse({ id: 9, name: 'ApplyReplayGain', status: 'queued' }, 201);
    }

    if (url.includes('/root/confirm')) {
      return options.confirm?.() ?? jsonResponse({ ...(libraries[0] as object), rootStatus: 'ready' });
    }

    if (url.includes('/api/v1/library')) {
      if (init?.method === 'POST') {
        return options.create?.() ?? jsonResponse({ ...LIBRARIES[0], id: 2, name: 'Singles' }, 201);
      }

      if (init?.method === 'DELETE') {
        return options.remove?.() ?? new Response(null, { status: 204 });
      }

      // The collection answers with every library; the item endpoint with the one that was saved.
      const id = Number(/\/api\/v1\/library\/(\d+)/.exec(url)?.[1] ?? 0);

      return id > 0
        ? jsonResponse(libraries.find((candidate) => (candidate as { id: number }).id === id) ?? libraries[0])
        : jsonResponse(libraries);
    }

    return new Response('not found', { status: 404 });
  });
}

describe('LibrarySettingsPage', () => {
  it('shows the default library with the minimum album size for the fewest-albums policy', async () => {
    install();

    renderApp();

    expect(await screen.findByDisplayValue('Music')).toBeInTheDocument();
    expect(screen.getByDisplayValue('/data/music')).toBeInTheDocument();
    expect(screen.getByLabelText('Minimum tracks per real album')).toBeInTheDocument();
  });

  it('saves the album policy as the camelCase string the API reads', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    await screen.findByDisplayValue('Music');
    await pickOption(user, 'Album policy', 'Singles only');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(async () => {
      const put = sent().find((request) => request.method === 'PUT');

      expect(put?.url).toContain('/api/v1/library/1');

      const body: unknown = put === undefined ? null : JSON.parse(await put.body);

      expect(body).toMatchObject({ albumPolicy: 'singlesOnly', layout: 'plexamp' });
    });
  });

  it('opens the Compact library dialog from the library card', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    await screen.findByDisplayValue('Music');
    await user.click(screen.getByRole('button', { name: 'Compact library…' }));

    const dialog = screen.getByRole('dialog');

    expect(await within(dialog).findByText('4 albums → 2 albums, 2 songs move to another album')).toBeInTheDocument();
  });

  it('saves the ReplayGain switch with the library', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    await screen.findByDisplayValue('Music');
    expect(screen.queryByRole('button', { name: 'Measure existing files' })).toBeNull();

    await user.click(screen.getByRole('switch', { name: /Write ReplayGain tags/ }));
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(async () => {
      const put = sent().find((request) => request.method === 'PUT');
      const body: unknown = put === undefined ? null : JSON.parse(await put.body);

      expect(body).toMatchObject({ replayGain: true });
    });
  });

  it('measures the existing files of a library with ReplayGain on', async () => {
    install(undefined, { library: { ...LIBRARIES[0], replayGain: true } });
    const user = userEvent.setup();

    renderApp();

    await screen.findByDisplayValue('Music');
    expect(screen.getByRole('switch', { name: /Write ReplayGain tags/ })).toBeChecked();

    await user.click(screen.getByRole('button', { name: 'Measure existing files' }));

    await waitFor(async () => {
      const post = sent().find((request) => request.method === 'POST' && request.url.includes('/api/v1/command'));
      const body: unknown = post === undefined ? null : JSON.parse(await post.body);

      expect(body).toEqual({ name: 'ApplyReplayGain', libraryId: 1 });
    });
  });

  it('hides the minimum album size for every other policy', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    await screen.findByDisplayValue('Music');
    await pickOption(user, 'Album policy', 'Singles only');

    expect(screen.queryByLabelText('Minimum tracks per real album')).toBeNull();
  });
});

describe('LibrarySettingsPage Plex', () => {
  beforeEach(() => {
    localStorage.clear();
  });

  it('links a Plex section and records where Plex sees the library root', async () => {
    install(undefined, { plexState: PLEX_STATE_SIGNED_IN });
    const user = userEvent.setup();

    renderApp();

    await screen.findByDisplayValue('Music');
    // The block waits for the Plex state, so the picker is not there on the first render.
    await screen.findByLabelText('Plex music section', { selector: 'input' });
    await pickOption(user, 'Plex music section', 'Music');

    // The chosen section's own first location is the placeholder the answer is compared against.
    expect(screen.getByLabelText('Library folder as Plex sees it')).toHaveAttribute('placeholder', '/music');
    expect(
      screen.getByText(
        'Where /data/music is mounted inside the Plex server, e.g. /music. Leave empty when Plex sees the same path.',
      ),
    ).toBeInTheDocument();

    await user.type(screen.getByLabelText('Library folder as Plex sees it'), '/music');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(async () => {
      const put = sent().find((request) => request.method === 'PUT');
      const body: unknown = put === undefined ? null : JSON.parse(await put.body);

      expect(body).toMatchObject({ plexSectionId: '3', plexLibraryPath: '/music' });
    });
  });

  it('points at Settings → Plex while no server is selected', async () => {
    install();

    renderApp();

    await screen.findByDisplayValue('Music');

    expect(screen.getByText(/Connect Plex in/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Settings → Plex' })).toBeInTheDocument();
    expect(screen.queryByLabelText('Plex music section')).toBeNull();
  });

  it('warns about Prefer local metadata for a library Plex would scan', async () => {
    install();

    renderApp();

    await screen.findByDisplayValue('Music');

    expect(screen.getByText(/Plex groups and names albums by their tags only when/)).toBeInTheDocument();
    expect(screen.getByText(/may rename or split albums/)).toBeInTheDocument();
    expect(screen.queryByText(/A flat or artist-only layout depends on it completely\./)).toBeNull();
  });

  it('adds the flat-layout warning to the notice', async () => {
    install(undefined, { library: { ...LIBRARIES[0], layout: 'flat' } });

    renderApp();

    await screen.findByDisplayValue('Music');

    expect(screen.getByText(/A flat or artist-only layout depends on it completely\./)).toBeInTheDocument();
  });

  it('adds the artist-layout warning to the notice', async () => {
    install(undefined, { library: { ...LIBRARIES[0], layout: 'artist' } });

    renderApp();

    await screen.findByDisplayValue('Music');

    expect(screen.getByText(/A flat or artist-only layout depends on it completely\./)).toBeInTheDocument();
  });

  it('remembers a dismissed notice for the library', async () => {
    install();
    const user = userEvent.setup();

    const { unmount } = renderApp();

    await screen.findByDisplayValue('Music');
    await user.click(screen.getByRole('button', { name: 'Dismiss' }));

    expect(screen.queryByText(/Plex groups and names albums/)).toBeNull();

    unmount();
    renderApp();

    await screen.findByDisplayValue('Music');

    expect(screen.queryByText(/Plex groups and names albums/)).toBeNull();
  });
});

describe('LibrarySettingsPage naming template', () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  it('previews the rendered path once typing settles', async () => {
    install();

    renderApp();

    await screen.findByDisplayValue('Music');

    const input = screen.getByLabelText('Naming template');

    vi.useFakeTimers();
    fireEvent.change(input, { target: { value: '{Artist Name}/{Track Title}' } });

    await act(async () => {
      await vi.advanceTimersByTimeAsync(400);
    });

    expect(screen.getByText(/Preview: Music\/Wondarr - Get Lucky\.m4a/)).toBeInTheDocument();

    // The mount already previewed the stored template, so the typing one is the last call.
    const posts = sent().filter((request) => request.url.includes('/preview'));
    const post = posts[posts.length - 1];

    expect(post?.method).toBe('POST');
    expect(post?.url).toContain('/api/v1/library/1/preview');
    expect(JSON.parse((await post?.body) ?? '{}')).toEqual({
      songId: null,
      template: '{Artist Name}/{Track Title}',
    });
  });

  it('shows the error instead of the path for a template that cannot be rendered', async () => {
    install(() => jsonResponse({ path: null, errors: ['Unknown token {Nope}.'] }));

    renderApp();

    await screen.findByDisplayValue('Music');

    vi.useFakeTimers();
    fireEvent.change(screen.getByLabelText('Naming template'), { target: { value: '{Nope}' } });

    await act(async () => {
      await vi.advanceTimersByTimeAsync(400);
    });

    expect(screen.getByText('Unknown token {Nope}.')).toBeInTheDocument();
    expect(screen.queryByText(/Preview:/)).toBeNull();
  });

  it('inserts a token from the helper at the cursor', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    await screen.findByDisplayValue('Music');

    const input = screen.getByLabelText<HTMLInputElement>('Naming template');

    input.setSelectionRange(0, 0);
    await user.click(screen.getByRole('button', { name: 'Tokens' }));
    await user.click(await screen.findByText('{Release Year}'));

    expect(input).toHaveValue('{Release Year}{Album Artist Name}/{Album Title}/{track:00} - {Track Title}');
  });

  it('resets the template to the selected layout preset', async () => {
    install();
    const user = userEvent.setup();

    renderApp();

    await screen.findByDisplayValue('Music');

    await user.click(screen.getByRole('button', { name: 'Reset to the Plexamp preset' }));

    expect(screen.getByLabelText('Naming template')).toHaveValue(
      '{Album Artist Name}/{Album Title}[ ({Release Year})]/{medium:0}{track:00} - {Track Title}',
    );
  });
});

describe('LibrarySettingsPage several libraries', () => {
  /** The default library and a second one under it, as `GET /api/v1/library` answers. */
  const TWO_LIBRARIES = [
    LIBRARIES[0],
    { ...LIBRARIES[0], id: 2, name: 'Singles', rootPath: '/data/singles', isDefault: false },
  ];

  it('shows every library as a tab, the default one badged, and one panel at a time', async () => {
    install(undefined, { libraries: TWO_LIBRARIES });
    const user = userEvent.setup();

    renderApp();

    const music = await screen.findByRole('tab', { name: /Music/ });

    expect(within(music).getByText('default')).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: /Singles/ })).toBeInTheDocument();

    // The chosen library's form is the one on show; the other waits hidden behind its tab.
    expect(screen.getByDisplayValue('/data/music')).toBeVisible();
    expect(screen.getByDisplayValue('/data/singles')).not.toBeVisible();

    await user.click(screen.getByRole('tab', { name: /Singles/ }));

    expect(await screen.findByDisplayValue('/data/singles')).toBeVisible();
    expect(screen.getByDisplayValue('/data/music')).not.toBeVisible();
  });

  it('offers Delete on the other libraries only, and deletes after the confirmation', async () => {
    install(undefined, { libraries: TWO_LIBRARIES });
    const user = userEvent.setup();

    renderApp();

    await screen.findByDisplayValue('Music');

    expect(screen.queryByRole('button', { name: 'Delete library…' })).toBeNull();

    await user.click(screen.getByRole('tab', { name: /Singles/ }));
    await screen.findByDisplayValue('/data/singles');
    await user.click(screen.getByRole('button', { name: 'Delete library…' }));

    const dialog = screen.getByRole('dialog');

    expect(within(dialog).getByText(/Delete the library Singles/)).toBeInTheDocument();

    await user.click(within(dialog).getByRole('button', { name: 'Delete library' }));

    await waitFor(() => {
      const remove = sent().find((request) => request.method === 'DELETE');

      expect(remove?.url).toContain('/api/v1/library/2');
    });
  });

  it('shows the first library once the open one is deleted', async () => {
    const libraries: unknown[] = [...TWO_LIBRARIES];
    install(undefined, {
      libraries,
      remove: () => {
        libraries.pop();

        return new Response(null, { status: 204 });
      },
    });
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('tab', { name: /Singles/ }));
    await user.click(await screen.findByRole('button', { name: 'Delete library…' }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Delete library' }));

    await waitFor(() => expect(screen.queryByRole('tab', { name: /Singles/ })).not.toBeInTheDocument());

    expect(screen.getByRole('tab', { name: /Music/ })).toHaveAttribute('aria-selected', 'true');
    expect(screen.getByDisplayValue('/data/music')).toBeVisible();
  });

  it('says what the API refused about a new library on its own field', async () => {
    install(undefined, {
      create: () =>
        jsonResponse(
          {
            title: 'The library was not accepted',
            detail: 'The root path overlaps another library.',
            errors: { rootPath: ['/data/singles is inside the library Singles at /data/singles.'] },
          },
          400,
        ),
    });
    const user = userEvent.setup();

    renderApp();

    await screen.findByDisplayValue('Music');
    await user.click(screen.getByRole('button', { name: 'Add library…' }));

    const dialog = screen.getByRole('dialog');

    await user.type(within(dialog).getByLabelText('Name'), 'Classical');
    await user.type(within(dialog).getByLabelText('Root path'), '/data/singles');
    await user.click(within(dialog).getByRole('button', { name: 'Add library' }));

    await waitFor(async () => {
      const post = sent().find((request) => request.method === 'POST' && request.url.endsWith('/api/v1/library'));

      expect(post).toBeDefined();

      const body: unknown = post === undefined ? null : JSON.parse(await post.body);

      expect(body).toMatchObject({ name: 'Classical', rootPath: '/data/singles', layout: 'artistAlbum' });
    });

    expect(
      within(dialog).getByText('/data/singles is inside the library Singles at /data/singles.'),
    ).toBeInTheDocument();
  });
});

describe('LibrarySettingsPage library folder', () => {
  it('shows nothing for a library whose folder is ready', async () => {
    install(undefined, { library: { ...LIBRARIES[0], rootStatus: 'ready' } });

    renderApp();

    await screen.findByDisplayValue('Music');
    expect(screen.queryByText('folder not ready')).toBeNull();
    expect(screen.queryByRole('button', { name: 'This is the right folder' })).toBeNull();
  });

  it('says a missing folder waits for its share, with nothing to confirm', async () => {
    install(undefined, { library: { ...LIBRARIES[0], rootStatus: 'missing' } });

    renderApp();

    expect(await screen.findByText('The library folder is missing')).toBeInTheDocument();
    expect(screen.getByText('folder not ready')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'This is the right folder' })).toBeNull();
  });

  it('says a share that does not answer may be hung', async () => {
    install(undefined, { library: { ...LIBRARIES[0], rootStatus: 'unresponsive' } });

    renderApp();

    expect(await screen.findByText('The library folder is not answering')).toBeInTheDocument();
    expect(screen.getByText('folder not ready')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'This is the right folder' })).toBeNull();
  });

  it('confirms an unmarked folder', async () => {
    install(undefined, { library: { ...LIBRARIES[0], rootStatus: 'unmarked' } });
    const user = userEvent.setup();

    renderApp();

    expect(await screen.findByText('This folder is not marked as the library')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'This is the right folder' }));

    await waitFor(() => {
      expect(
        sent().some((request) => request.method === 'POST' && request.url.endsWith('/api/v1/library/1/root/confirm')),
      ).toBe(true);
    });
  });

  it('shows why the folder could not be confirmed', async () => {
    install(undefined, {
      library: { ...LIBRARIES[0], rootStatus: 'unmarked' },
      confirm: () =>
        jsonResponse(
          {
            title: 'One or more validation errors occurred.',
            status: 400,
            errors: { rootPath: ['/data/music does not exist; mount or create it first.'] },
          },
          400,
        ),
    });
    const user = userEvent.setup();

    renderApp();

    await user.click(await screen.findByRole('button', { name: 'This is the right folder' }));

    expect(await screen.findByText('/data/music does not exist; mount or create it first.')).toBeInTheDocument();
  });
});

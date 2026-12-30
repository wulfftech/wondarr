import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ApiProvider } from '../api/ApiProvider';
import { useFeedbackStatus } from '../api/feedback';
import { applyEventMessage, EventStreamStatusContext } from '../app/signalr';
import { createTestConfig, installFetch, jsonResponse } from '../test/helpers';
import { theme } from '../theme/theme';
import { AppLayout } from './AppLayout';

/**
 * The shell on its own: the phone-width navbar toggle and the live-updates indicator. jsdom's viewport
 * is always 1024px wide, so "collapsed" is read from the stylesheet Mantine emits for the mobile breakpoint.
 */

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

const FEEDBACK_STATUS = {
  tokenConfigured: true,
  autoRaise: true,
  repository: 'wulfftech/wondarr',
  repositoryUrl: 'https://github.com/wulfftech/wondarr',
  maxTextLength: 4000,
};

function renderLayout(connected = true, client = new QueryClient()) {
  installFetch(() => jsonResponse([]));

  return renderShell(connected, client);
}

/** Shows when the feedback status has an answer; it shares the header button's query, so they render together. */
function FeedbackStatusProbe() {
  const status = useFeedbackStatus();

  return status.data === undefined ? null : <span data-testid="feedback-status-answered" />;
}

/** The shell with whatever `fetch` the test installed. */
function renderShell(connected = true, client = new QueryClient()) {
  return render(
    <MantineProvider theme={theme} env="test">
      <ApiProvider config={createTestConfig()}>
        <QueryClientProvider client={client}>
          <EventStreamStatusContext.Provider value={connected}>
            <MemoryRouter>
              <FeedbackStatusProbe />
              <AppLayout />
            </MemoryRouter>
          </EventStreamStatusContext.Provider>
        </QueryClientProvider>
      </ApiProvider>
    </MantineProvider>,
  );
}

/** Whether Mantine's mobile media query currently slides the navbar out of view. */
function navbarCollapsedOnMobile(): boolean {
  const css = [...document.querySelectorAll('style')].map((style) => style.textContent ?? '').join('\n');
  const mobile = /@media\s*\(max-width:[^)]*\)\s*\{\s*:root\{[^}]*\}/.exec(css)?.[0] ?? '';

  return mobile.includes('--app-shell-navbar-transform:');
}

/** The navbar toggle. It only shows at phone width, so here it is `display: none` and has no role to find it by. */
function getBurger(): HTMLElement {
  return screen.getByLabelText('Toggle navigation', { selector: 'button' });
}

describe('AppLayout', () => {
  it('opens and closes the navbar from the burger at phone width', async () => {
    const user = userEvent.setup();
    renderLayout();

    const burger = getBurger();

    expect(navbarCollapsedOnMobile()).toBe(true);

    await user.click(burger);
    await waitFor(() => expect(navbarCollapsedOnMobile()).toBe(false));

    await user.click(burger);
    await waitFor(() => expect(navbarCollapsedOnMobile()).toBe(true));
  });

  it('closes the navbar when a link is followed', async () => {
    const user = userEvent.setup();
    renderLayout();

    await user.click(getBurger());
    await waitFor(() => expect(navbarCollapsedOnMobile()).toBe(false));

    await user.click(screen.getByRole('link', { name: 'Wanted' }));

    await waitFor(() => expect(navbarCollapsedOnMobile()).toBe(true));
  });

  it('shows the disconnected badge only after a grace period, and announces it politely', () => {
    vi.useFakeTimers();
    const { unmount } = renderLayout(true);

    act(() => {
      vi.advanceTimersByTime(5000);
    });
    expect(screen.queryByText(/Live updates disconnected/)).not.toBeInTheDocument();

    unmount();
    renderLayout(false);

    // The live region is always there, and empty until the grace period has passed.
    const region = screen.getByRole('status');

    expect(region).toHaveAttribute('aria-live', 'polite');
    expect(region).toHaveTextContent('');

    act(() => {
      vi.advanceTimersByTime(1000);
    });
    expect(region).toHaveTextContent('');

    act(() => {
      vi.advanceTimersByTime(1500);
    });
    expect(region).toHaveTextContent('Live updates disconnected — reconnecting…');
  });

  it('closes the navbar when the link for the page already open is tapped', async () => {
    const user = userEvent.setup();
    renderLayout();

    await user.click(screen.getByRole('link', { name: 'Wanted' }));
    await user.click(getBurger());
    await waitFor(() => expect(navbarCollapsedOnMobile()).toBe(false));

    await user.click(screen.getByRole('link', { name: 'Wanted' }));

    await waitFor(() => expect(navbarCollapsedOnMobile()).toBe(true));
  });

  it('updates the Health badge from a SignalR push in the real message shape', async () => {
    const client = new QueryClient();
    renderLayout(true, client);

    // The first read: nothing wrong.
    expect(await screen.findByLabelText('0 health issues')).toBeInTheDocument();

    act(() => {
      applyEventMessage(client, {
        name: 'health',
        body: {
          action: 'sync',
          resource: [{ source: 'Slskd', type: 'error', message: 'slskd is down', wikiUrl: null }],
        },
      });
    });

    expect(await screen.findByLabelText('1 health issue')).toBeInTheDocument();
  });

  describe('the Match badge', () => {
    const SUMMARY = { pending: 0, adopted: 4, ambiguous: 2, unmatched: 9, ignored: 0, missing: 0, needsAttention: 11 };

    function installMatchRoutes(videosEnabled: boolean) {
      installFetch((url) => {
        if (/\/api\/v1\/matchqueue\?/.test(url)) {
          return jsonResponse({ page: 1, pageSize: 1, totalRecords: 3, records: [] });
        }

        if (url.endsWith('/musicvideo/settings')) {
          return jsonResponse({ enabled: videosEnabled });
        }

        if (url.endsWith('/musicvideo/match/summary')) {
          return jsonResponse(SUMMARY);
        }

        return jsonResponse([]);
      });
    }

    it('adds the music videos that fit more than one song to the reference files, and leaves out the unmatched', async () => {
      installMatchRoutes(true);
      renderShell();

      const badge = await screen.findByLabelText('5 to review: 3 music files, 2 music videos');

      // 3 reference files + 2 ambiguous videos; the 9 unmatched are not in the library, so nothing is to be done.
      expect(badge).toHaveTextContent('5');
    });

    it('leaves a zero part out of the label', async () => {
      installFetch((url) => {
        if (/\/api\/v1\/matchqueue\?/.test(url)) {
          return jsonResponse({ page: 1, pageSize: 1, totalRecords: 0, records: [] });
        }

        if (url.endsWith('/musicvideo/settings')) {
          return jsonResponse({ enabled: true });
        }

        if (url.endsWith('/musicvideo/match/summary')) {
          return jsonResponse({ ...SUMMARY, ambiguous: 1 });
        }

        return jsonResponse([]);
      });
      renderShell();

      expect(await screen.findByLabelText('1 to review: 1 music video')).toHaveTextContent('1');
    });

    it('shows no badge until the music video count has loaded, then the whole count', async () => {
      let release: () => void = () => undefined;
      const gate = new Promise<void>((resolve) => {
        release = resolve;
      });

      const mock = installFetch(async (url) => {
        if (/\/api\/v1\/matchqueue\?/.test(url)) {
          return jsonResponse({ page: 1, pageSize: 1, totalRecords: 3, records: [] });
        }

        if (url.endsWith('/musicvideo/settings')) {
          return jsonResponse({ enabled: true });
        }

        if (url.endsWith('/musicvideo/match/summary')) {
          await gate;

          return jsonResponse({ ...SUMMARY, ambiguous: 36 });
        }

        return jsonResponse([]);
      });
      renderShell();

      await screen.findByRole('link', { name: /Match/ });
      await waitFor(() => expect(mock.calls.some((call) => call.url.endsWith('/musicvideo/match/summary'))).toBe(true));
      expect(screen.queryByLabelText(/to review/)).not.toBeInTheDocument();

      release();

      expect(await screen.findByLabelText('39 to review: 3 music files, 36 music videos')).toHaveTextContent('39');
    });

    it('counts only the reference files while music videos are off', async () => {
      installMatchRoutes(false);
      renderShell();

      const badge = await screen.findByLabelText('3 to review: 3 music files');

      expect(badge).toHaveTextContent('3');
    });
  });

  it('shows no feedback button without a token', async () => {
    installFetch((url) =>
      url.endsWith('/api/v1/feedback')
        ? jsonResponse({ ...FEEDBACK_STATUS, tokenConfigured: false })
        : jsonResponse([]),
    );
    renderShell();

    await screen.findByTestId('feedback-status-answered');

    expect(screen.queryByRole('button', { name: 'Send feedback' })).not.toBeInTheDocument();
  });

  it('puts the feedback button right before the theme toggle once a token is set', async () => {
    installFetch((url) => (url.endsWith('/api/v1/feedback') ? jsonResponse(FEEDBACK_STATUS) : jsonResponse([])));
    renderShell();

    await screen.findByRole('button', { name: 'Send feedback' });

    const names = within(screen.getByRole('banner'))
      .getAllByRole('button')
      .map((button) => button.getAttribute('aria-label'));

    expect(names.indexOf('Toggle the colour scheme') - names.indexOf('Send feedback')).toBe(1);
  });

  it('lists Settings and System last, with the System pages under System', async () => {
    const user = userEvent.setup();
    renderLayout();

    const nav = screen.getByRole('navigation');
    const system = within(nav).getByRole('button', { name: 'System' });

    expect(within(nav).queryByRole('link', { name: 'Updates' })).not.toBeInTheDocument();

    await user.click(system);

    for (const name of ['Status', 'Updates', 'Tasks', 'Backup', 'Logs']) {
      expect(await within(nav).findByRole('link', { name })).toBeVisible();
    }

    const labels = [...nav.querySelectorAll('a, button')].map((item) => item.textContent);
    expect(labels.slice(labels.indexOf('Settings'))).toEqual([
      'Settings',
      'System',
      'Status',
      'Updates',
      'Tasks',
      'Backup',
      'Logs',
    ]);
  });
});

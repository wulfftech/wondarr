import { screen, waitFor, within, type BoundFunctions, type queries } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ProxyCheckResult, ProxySignIn } from '../../api/proxySignIn';
import type { SecuritySettings } from '../../api/securitySettings';
import { HEALTH_ENTRIES, SYSTEM_STATUS } from '../../test/fixtures';
import { installFetch, jsonResponse, renderApp, resetLocation } from '../../test/helpers';

const KEY = `${'ab'.repeat(30)}3f9c`;
const OFF: ProxySignIn = {
  enabled: false,
  keyHeader: 'X-Wondarr-Proxy-Key',
  key: KEY,
  userHeader: 'Remote-User',
  allowedUsers: [],
};
const PASSED: ProxyCheckResult = { keyReceived: true, userHeader: 'received', user: 'alice' };

interface Call {
  url: string;
  method: string;
  headers: Headers;
  body: string;
}

let calls: Call[];

beforeEach(() => {
  resetLocation('/settings/general');
  calls = [];
  // jsdom has no scrollIntoView, which Mantine's combobox calls as it opens.
  Element.prototype.scrollIntoView = vi.fn();
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function install({
  proxy = OFF,
  check = PASSED,
  loginRule = 'everyone',
}: { proxy?: ProxySignIn; check?: ProxyCheckResult; loginRule?: SecuritySettings['loginRule'] } = {}): void {
  let security: SecuritySettings = {
    requireLocalHost: true,
    requireLocalHostLocked: false,
    loginRule,
    loginRuleLocked: false,
  };
  let current = proxy;

  installFetch(async (url, init) => {
    const input = vi.mocked(fetch).mock.calls.at(-1)?.[0];
    const body =
      input instanceof Request ? await input.clone().text() : typeof init?.body === 'string' ? init.body : '';
    calls.push({ url, method: init?.method ?? 'GET', headers: new Headers(init?.headers), body });

    if (url.endsWith('/login/proxy/check')) {
      return jsonResponse(check);
    }

    if (url.endsWith('/config/proxy-sign-in/key')) {
      current = { ...current, key: 'c'.repeat(64) };

      return jsonResponse(current);
    }

    if (url.endsWith('/config/proxy-sign-in')) {
      if (init?.method === 'PUT') {
        current = { ...current, ...(JSON.parse(body) as Partial<ProxySignIn>) };
      }

      return jsonResponse(current);
    }

    if (url.endsWith('/config/security/require-login')) {
      security = { ...security, loginRule: 'everyone' };

      return jsonResponse(security);
    }

    if (url.endsWith('/config/security')) {
      return jsonResponse(security);
    }

    if (url.includes('/api/v1/system/status')) {
      return jsonResponse(SYSTEM_STATUS);
    }

    if (url.includes('/api/v1/health')) {
      return jsonResponse(HEALTH_ENTRIES);
    }

    if (url.includes('/api/v1/auth/user')) {
      return jsonResponse({ configured: true, username: 'admin' });
    }

    return new Response('not found', { status: 404 });
  });
}

/** The form of the card, so its Save is not mistaken for another card's. */
async function form(): Promise<BoundFunctions<typeof queries>> {
  const toggle = await screen.findByRole('switch', { name: 'Sign in through the proxy' });

  return within(toggle.closest('form') as HTMLFormElement);
}

function puts(): Call[] {
  return calls.filter((call) => call.method === 'PUT');
}

describe('ProxySignInCard', () => {
  it('tests the proxy with a made-up name before it switches on, then saves', async () => {
    const user = userEvent.setup();
    install();
    renderApp();
    const card = await form();

    await user.click(card.getByRole('switch', { name: 'Sign in through the proxy' }));
    await user.type(card.getByRole('textbox', { name: 'Add a user' }), 'alice{Enter}');
    await user.click(card.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(puts()).toHaveLength(1));
    const check = calls.find((call) => call.url.endsWith('/login/proxy/check'));
    const sent = JSON.parse(check?.body ?? '{}') as { userHeader: string; probe: string };
    expect(sent.userHeader).toBe('Remote-User');
    expect(sent.probe.length).toBeGreaterThanOrEqual(16);
    expect(check?.headers.get('Remote-User')).toBe(sent.probe);
    expect(JSON.parse(puts()[0]?.body ?? '{}')).toEqual({
      enabled: true,
      userHeader: 'Remote-User',
      allowedUsers: [{ name: 'alice', access: 'read' }],
    });
    expect(await card.findByText('Saved')).toBeInTheDocument();
  });

  it('does not switch on when the made-up name came through, and says what to change', async () => {
    const user = userEvent.setup();
    install({ check: { keyReceived: true, userHeader: 'notOverwritten', user: null } });
    renderApp();
    const card = await form();

    await user.click(card.getByRole('switch', { name: 'Sign in through the proxy' }));
    await user.click(card.getByRole('button', { name: 'Save' }));

    expect(await card.findByText('Not overwritten')).toBeInTheDocument();
    expect(card.getByText(/passes on a Remote-User header sent by the browser/)).toBeInTheDocument();
    expect(puts()).toHaveLength(0);
  });

  it('shows that the key did not arrive', async () => {
    const user = userEvent.setup();
    install({ check: { keyReceived: false, userHeader: 'unknown', user: null } });
    renderApp();
    const card = await form();

    await user.click(card.getByRole('button', { name: 'Test' }));

    expect(await card.findByText('Not received')).toBeInTheDocument();
    expect(card.queryByText('User header', { selector: 'p' })).not.toBeInTheDocument();

    // The result goes with what it was about.
    await user.type(card.getByRole('textbox', { name: 'User header' }), 'x');
    expect(card.queryByText('Not received')).not.toBeInTheDocument();
  });

  it('saves without a test when it only takes somebody off the list', async () => {
    const user = userEvent.setup();
    install({
      proxy: {
        ...OFF,
        enabled: true,
        allowedUsers: [
          { name: 'alice', access: 'manage' },
          { name: 'bob', access: 'read' },
        ],
      },
    });
    renderApp();
    const card = await form();

    await user.click(card.getByRole('button', { name: 'Remove bob' }));
    await user.click(card.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(puts()).toHaveLength(1));
    expect(JSON.parse(puts()[0]?.body ?? '{}')).toMatchObject({
      enabled: true,
      allowedUsers: [{ name: 'alice', access: 'manage' }],
    });
    expect(calls.some((call) => call.url.endsWith('/login/proxy/check'))).toBe(false);
  });

  it('masks the key, and asks before replacing one that is in use', async () => {
    const user = userEvent.setup();
    install({ proxy: { ...OFF, enabled: true, allowedUsers: [{ name: 'alice', access: 'read' }] } });
    renderApp();
    const card = await form();

    expect(card.getByTestId('proxy-key')).toHaveTextContent('X-Wondarr-Proxy-Key: ••••••••3f9c');
    expect(document.body).not.toHaveTextContent(KEY);

    await user.click(card.getByRole('button', { name: 'New key' }));
    expect(await screen.findByText('Proxy sign-in stops until the proxy has the new key.')).toBeInTheDocument();
    expect(calls.some((call) => call.url.endsWith('/key'))).toBe(false);

    await user.click(screen.getByRole('button', { name: 'Make new key' }));
    await waitFor(() => expect(screen.getByTestId('proxy-key')).toHaveTextContent('••••••••cccc'));
  });

  it.each([
    ['localNetworkSkips', /The local network skips the login/],
    ['off', /The login is off/],
  ] as const)('offers to require the login everywhere when the rule is %s', async (loginRule, message) => {
    const user = userEvent.setup();
    install({ loginRule });
    renderApp();

    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(screen.queryByRole('switch', { name: 'Sign in through the proxy' })).not.toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Require the login everywhere' }));
    expect(calls.some((call) => call.url.endsWith('/require-login'))).toBe(false);
    await user.click(await screen.findByRole('button', { name: 'Require it' }));
    expect(await screen.findByRole('switch', { name: 'Sign in through the proxy' })).toBeInTheDocument();
  });

  it('adds a name typed and left, at Read, and keeps the level picked for it', async () => {
    const user = userEvent.setup();
    install({ proxy: { ...OFF, enabled: true, allowedUsers: [{ name: 'alice', access: 'read' }] } });
    renderApp();
    const card = await form();

    await user.click(card.getByRole('combobox', { name: 'Access, alice' }));
    await user.click(screen.getByRole('option', { name: 'Admin' }));
    await user.type(card.getByRole('textbox', { name: 'Add a user' }), ' bob ');
    await user.click(card.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(puts()).toHaveLength(1));
    expect(JSON.parse(puts()[0]?.body ?? '{}')).toMatchObject({
      allowedUsers: [
        { name: 'alice', access: 'admin' },
        { name: 'bob', access: 'read' },
      ],
    });
  });
});

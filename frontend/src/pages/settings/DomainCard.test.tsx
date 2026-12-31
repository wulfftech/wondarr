import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { DomainCheckItem, DomainMatch, DomainSignIn } from '../../api/domainSignIn';
import { HEALTH_ENTRIES, SYSTEM_STATUS } from '../../test/fixtures';
import { installFetch, jsonResponse, renderApp, resetLocation } from '../../test/helpers';

const NOT_CONNECTED: DomainSignIn = {
  connected: false,
  secure: true,
  currentHost: 'wondarr.example.lan',
  domain: null,
  controller: null,
  accountName: '',
  hosts: [],
  allowed: [],
  windowsSignIn: false,
};
const CONNECTED: DomainSignIn = {
  ...NOT_CONNECTED,
  connected: true,
  domain: 'example.lan',
  accountName: 'WONDARR$',
  hosts: ['wondarr.example.lan'],
  allowed: [
    { sid: 'S-1-5-21-1-2-3-1105', name: 'Wondarr Users', kind: 'group', access: 'manage' },
    { sid: 'S-1-5-21-1-2-3-1106', name: 'alice', kind: 'user', access: 'read' },
  ],
};
const DIRECTORY: DomainMatch[] = [
  { sid: 'S-1-5-21-1-2-3-1107', name: 'Family', fullName: null, kind: 'group' },
  { sid: 'S-1-5-21-1-2-3-1105', name: 'Wondarr Users', fullName: null, kind: 'group' },
  { sid: 'S-1-5-21-1-2-3-1108', name: 'bob', fullName: 'Robert Example', kind: 'user' },
];
const LEFT = { state: NOT_CONNECTED, links: [] };

/** A domain user as Settings → Users has them. */
function domainUser(id: number, name: string, extra: Record<string, unknown> = {}) {
  return { id, name, domainName: name, hasPassword: false, isLastAdmin: false, ...extra };
}

const COMMAND = "New-ADComputer WONDARR -AccountPassword 'made-up'";

let calls: { path: string; method: string; body: unknown }[];
let users: unknown[];

beforeEach(() => {
  resetLocation('/settings/general');
  calls = [];
  // jsdom has no scrollIntoView, which Mantine's combobox calls as it opens.
  Element.prototype.scrollIntoView = vi.fn();
  users = [];
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function refusal(field: string, message: string): Response {
  return jsonResponse({ title: 'One or more validation errors occurred.', errors: { [field]: [message] } }, 400);
}

function install(start: DomainSignIn, answers: Record<string, () => Response> = {}): void {
  installFetch(async (url, init) => {
    const input = vi.mocked(fetch).mock.calls.at(-1)?.[0];
    const text =
      input instanceof Request ? await input.clone().text() : typeof init?.body === 'string' ? init.body : '';
    const path = new URL(url, 'http://localhost').pathname;
    const method = init?.method ?? 'GET';

    if (path.startsWith('/api/v1/config/domain-sign-in')) {
      const action = path.slice('/api/v1/config/domain-sign-in'.length);
      calls.push({ path: action, method, body: text === '' ? null : JSON.parse(text) });

      if (action === '/directory' && answers['GET /directory'] === undefined) {
        const term = (new URL(url, 'http://localhost').searchParams.get('term') ?? '').toLowerCase();

        return jsonResponse(
          DIRECTORY.filter((match) => `${match.name} ${match.fullName ?? ''}`.toLowerCase().includes(term)),
        );
      }

      return answers[`${method} ${action}`]?.() ?? jsonResponse(start);
    }

    if (path.startsWith('/api/v1/user/')) {
      const answer = answers[`${method} user/${path.split('/')[4] ?? ''}`];

      if (answer !== undefined) {
        return answer();
      }
    }

    if (path === '/api/v1/user') {
      return jsonResponse(users);
    }

    if (path === '/api/v1/config/security') {
      return jsonResponse({
        requireLocalHost: true,
        requireLocalHostLocked: false,
        loginRule: 'everyone',
        loginRuleLocked: false,
      });
    }

    if (path === '/api/v1/system/status') {
      return jsonResponse(SYSTEM_STATUS);
    }

    if (path === '/api/v1/health') {
      return jsonResponse(HEALTH_ENTRIES);
    }

    if (path === '/api/v1/auth/user') {
      return jsonResponse({ configured: true, username: 'admin' });
    }

    return new Response('not found', { status: 404 });
  });
}

function sent(path: string): unknown {
  return calls.find((call) => call.path === path && call.method !== 'GET')?.body;
}

describe('DomainCard', () => {
  it('joins with an admin login, and suggests the address the page was opened by', async () => {
    const user = userEvent.setup();
    install(NOT_CONNECTED, { 'POST /join': () => jsonResponse(CONNECTED) });
    renderApp();

    await user.type(await screen.findByLabelText('Domain name'), 'example.lan');
    await user.type(screen.getByLabelText('Domain username'), 'admin');
    await user.type(screen.getByLabelText('Domain password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Join domain' }));

    expect(await screen.findByText('Connected')).toBeInTheDocument();
    expect(sent('/join')).toEqual({
      domain: 'example.lan',
      controller: null,
      hosts: ['wondarr.example.lan'],
      adminUsername: 'admin',
      adminPassword: 'secret',
    });
  });

  it('shows a refusal at its field and forgets the password', async () => {
    const user = userEvent.setup();
    install(NOT_CONNECTED, {
      'POST /join': () => refusal('adminPassword', 'The username or the password is wrong.'),
    });
    renderApp();

    await user.type(await screen.findByLabelText('Domain name'), 'example.lan');
    await user.type(screen.getByLabelText('Domain username'), 'admin');
    await user.type(screen.getByLabelText('Domain password'), 'wrong');
    await user.click(screen.getByRole('button', { name: 'Join domain' }));

    expect(await screen.findByText('The username or the password is wrong.')).toBeInTheDocument();
    expect(screen.getByLabelText('Domain password')).toHaveValue('');
    expect(screen.getByLabelText('Domain username')).toHaveValue('admin');
  });

  it('makes a command and connects once it has been run', async () => {
    const user = userEvent.setup();
    install(NOT_CONNECTED, {
      'POST /command': () => jsonResponse({ command: COMMAND }),
      'POST /connect': () => refusal('command', 'The domain does not know the account. Run the command first.'),
    });
    renderApp();

    await user.click(await screen.findByRole('radio', { name: 'Use a command' }));
    expect(screen.queryByLabelText('Domain password')).not.toBeInTheDocument();
    await user.type(screen.getByLabelText('Domain name'), 'example.lan');
    await user.click(screen.getByRole('button', { name: 'Make command' }));
    expect(await screen.findByTestId('domain-command')).toHaveTextContent(COMMAND);

    await user.click(screen.getByRole('button', { name: 'Connect' }));
    expect(await screen.findByText(/Run the command first/)).toBeInTheDocument();

    // Another domain needs another command.
    await user.type(screen.getByLabelText('Domain name'), 'x');
    expect(screen.queryByTestId('domain-command')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Make command' })).toBeInTheDocument();
  });

  it('asks for https before anything else', async () => {
    install({ ...NOT_CONNECTED, secure: false });
    renderApp();

    expect(await screen.findByText('Open Wondarr by its https address to connect a domain.')).toBeInTheDocument();
    expect(screen.queryByLabelText('Domain password')).not.toBeInTheDocument();
  });

  it('picks groups and users out of the domain, and saves them with the Windows switch', async () => {
    const user = userEvent.setup();
    install(CONNECTED, { 'PUT ': () => jsonResponse({ ...CONNECTED, windowsSignIn: true }) });
    renderApp();

    const toggle = await screen.findByRole('switch', { name: 'Windows sign-in' });
    const card = within(toggle.closest('form') as HTMLFormElement);
    await user.click(toggle);
    const picker = card.getByRole('combobox', { name: 'Add a group or user' });
    await user.click(picker);

    // Everything is there before anything is typed, except what is on the list already.
    expect(await screen.findByRole('option', { name: 'Family' })).toBeInTheDocument();
    expect(screen.queryByRole('option', { name: 'Wondarr Users' })).not.toBeInTheDocument();

    // A name that is only shown in the directory finds its owner as well.
    await user.type(picker, 'robert');
    await waitFor(() => {
      expect(screen.queryByRole('option', { name: 'Family' })).not.toBeInTheDocument();
    });
    await user.click(screen.getByRole('option', { name: 'bob Robert Example' }));
    expect(picker).toHaveValue('');
    await user.click(card.getByRole('button', { name: 'Save' }));

    expect(await card.findByText('Saved')).toBeInTheDocument();
    expect(sent('')).toEqual({
      allowed: [
        { sid: 'S-1-5-21-1-2-3-1105', access: 'manage' },
        { sid: 'S-1-5-21-1-2-3-1106', access: 'read' },
        { sid: 'S-1-5-21-1-2-3-1108', access: 'read' },
      ],
      windowsSignIn: true,
    });
  });

  it('takes no name the domain does not have', async () => {
    const user = userEvent.setup();
    install(CONNECTED);
    renderApp();

    await user.type(await screen.findByRole('combobox', { name: 'Add a group or user' }), 'nobody{Enter}');

    expect(await screen.findByText('No matches')).toBeInTheDocument();
    await user.keyboard('{Enter}');
    expect(calls.some((call) => call.method === 'PUT')).toBe(false);
  });

  it('says so when the domain cannot be searched', async () => {
    const user = userEvent.setup();
    install(CONNECTED, { 'GET /directory': () => refusal('controller', 'The domain controller does not answer.') });
    renderApp();

    await user.click(await screen.findByRole('combobox', { name: 'Add a group or user' }));

    expect(await screen.findByText('The domain controller does not answer.')).toBeInTheDocument();
  });

  it('names what the test found', async () => {
    const user = userEvent.setup();
    const items: DomainCheckItem[] = [
      { name: 'controller', ok: true, problem: null },
      { name: 'account', ok: false, problem: 'NotAllowed' },
      { name: 'hosts', ok: false, problem: 'music.example.lan' },
    ];
    install(CONNECTED, { 'POST /test': () => jsonResponse(items) });
    renderApp();

    const toggle = await screen.findByRole('switch', { name: 'Windows sign-in' });
    const card = within(toggle.closest('form') as HTMLFormElement);
    await user.click(card.getByRole('button', { name: 'Test' }));

    const list = await card.findByRole('list', { name: 'Test' });
    expect(within(list).getByText('OK')).toBeInTheDocument();
    expect(within(list).getByText('Refused')).toBeInTheDocument();
    expect(within(list).getByText('Missing: music.example.lan')).toBeInTheDocument();
  });

  it('leaves without an admin login, after saying what stays behind', async () => {
    const user = userEvent.setup();
    install(CONNECTED, { 'POST /leave': () => jsonResponse(LEFT) });
    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Leave domain' }));
    const dialog = within(await screen.findByRole('dialog'));
    expect(dialog.getByText(/WONDARR\$ stays in the domain/)).toBeInTheDocument();
    await user.click(dialog.getByRole('button', { name: 'Leave domain' }));

    expect(await screen.findByLabelText('Domain name')).toBeInTheDocument();
    expect(sent('/leave')).toEqual({ adminUsername: '', adminPassword: '', users: [] });
  });

  it('offers no admin login over plain http, but still leaves', async () => {
    const user = userEvent.setup();
    install({ ...CONNECTED, secure: false }, { 'POST /leave': () => jsonResponse(LEFT) });
    renderApp();

    expect(await screen.findByRole('button', { name: 'Change web addresses' })).toBeDisabled();
    await user.click(screen.getByRole('button', { name: 'Leave domain' }));
    const dialog = within(await screen.findByRole('dialog'));
    expect(dialog.queryByLabelText('Domain password')).not.toBeInTheDocument();
    await user.click(dialog.getByRole('button', { name: 'Leave domain' }));

    await waitFor(() => expect(sent('/leave')).toEqual({ adminUsername: '', adminPassword: '', users: [] }));
  });

  it('shows the connection a failed join left behind', async () => {
    const user = userEvent.setup();
    let joined = false;
    install(NOT_CONNECTED, {
      'POST /join': () => {
        joined = true;

        return refusal('domain', 'The clocks of Wondarr and the domain controller are more than five minutes apart.');
      },
      'GET ': () => jsonResponse(joined ? CONNECTED : NOT_CONNECTED),
    });
    renderApp();

    await user.type(await screen.findByLabelText('Domain name'), 'example.lan');
    await user.click(screen.getByRole('button', { name: 'Join domain' }));

    expect(await screen.findByRole('button', { name: 'Leave domain' })).toBeInTheDocument();
  });

  it('changes the web addresses with an admin login', async () => {
    const user = userEvent.setup();
    install(CONNECTED, { 'POST /hosts': () => jsonResponse(CONNECTED) });
    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Change web addresses' }));
    const dialog = within(await screen.findByRole('dialog'));
    await user.type(dialog.getByLabelText('Domain username'), 'admin');
    await user.type(dialog.getByLabelText('Domain password'), 'secret');
    await user.click(dialog.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(sent('/hosts')).toEqual({
      hosts: ['wondarr.example.lan'],
      adminUsername: 'admin',
      adminPassword: 'secret',
    });
  });

  it('takes a name off the allowed list and changes a level', async () => {
    const user = userEvent.setup();
    install(CONNECTED, { 'PUT ': () => jsonResponse(CONNECTED) });
    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Remove alice' }));
    await user.click(screen.getByRole('combobox', { name: 'Access, Wondarr Users' }));
    await user.click(screen.getByRole('option', { name: 'Admin' }));
    const card = within(screen.getByRole('switch', { name: 'Windows sign-in' }).closest('form') as HTMLFormElement);
    await user.click(card.getByRole('button', { name: 'Save' }));

    await waitFor(() =>
      expect(sent('')).toEqual({
        allowed: [{ sid: 'S-1-5-21-1-2-3-1105', access: 'admin' }],
        windowsSignIn: false,
      }),
    );
  });

  it('converts or removes each domain user on leaving, and shows the links once', async () => {
    const user = userEvent.setup();
    users = [
      domainUser(1, 'owner', { hasPassword: true, isLastAdmin: true }),
      domainUser(2, 'alice'),
      domainUser(3, 'bob'),
      { id: 4, name: 'carol', domainName: null, hasPassword: true, isLastAdmin: false },
    ];
    install(CONNECTED, {
      'POST /leave': () =>
        jsonResponse({
          state: NOT_CONNECTED,
          links: [{ id: 2, name: 'alice', url: '/login/password?token=t1', expiresAt: '2026-01-08T00:00:00Z' }],
        }),
    });
    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Leave domain' }));
    const dialog = within(await screen.findByRole('dialog'));
    const bob = within(await dialog.findByRole('group', { name: 'bob' }));
    expect(dialog.queryByRole('group', { name: 'carol' })).not.toBeInTheDocument();
    expect(within(dialog.getByRole('group', { name: 'owner' })).getByText('Has password')).toBeInTheDocument();
    expect(within(dialog.getByRole('group', { name: 'owner' })).getByRole('radio', { name: 'Remove' })).toBeDisabled();

    const all = within(dialog.getByRole('radiogroup', { name: 'All domain users' }));
    await user.click(all.getByRole('radio', { name: 'Remove' }));
    await user.click(within(dialog.getByRole('group', { name: 'alice' })).getByRole('radio', { name: 'Convert' }));
    expect(bob.getByRole('radio', { name: 'Remove' })).toBeChecked();
    await user.click(dialog.getByRole('button', { name: 'Leave domain' }));

    expect(await dialog.findByLabelText('alice')).toHaveValue(`${window.location.origin}/login/password?token=t1`);
    expect(sent('/leave')).toMatchObject({
      users: [
        { id: 1, action: 'convert' },
        { id: 2, action: 'convert' },
        { id: 3, action: 'remove' },
      ],
    });
    // Still the connected card behind the links.
    expect(screen.queryByLabelText('Domain name')).not.toBeInTheDocument();

    await user.click(dialog.getByRole('button', { name: 'Done' }));
    expect(await screen.findByLabelText('Domain name')).toBeInTheDocument();
  });

  it('never saves back a list that the Users page has changed since', async () => {
    const user = userEvent.setup();
    let now = CONNECTED;
    users = [
      domainUser(2, 'alice', {
        username: 'alice',
        hasPassword: true,
        access: 'read',
        ownAccess: 'read',
        enabled: true,
      }),
    ];
    install(CONNECTED, {
      'GET ': () => jsonResponse(now),
      'PUT ': () => jsonResponse(now),
      'DELETE user/2': () => {
        now = { ...CONNECTED, allowed: CONNECTED.allowed.slice(0, 1) };

        return jsonResponse(domainUser(2, 'alice'));
      },
    });
    renderApp();

    expect(await screen.findByRole('button', { name: 'Remove alice' })).toBeInTheDocument();
    await user.click(screen.getByRole('radio', { name: 'Users' }));
    await user.click(await screen.findByRole('button', { name: 'Actions for alice' }));
    await user.click(screen.getByRole('menuitem', { name: 'Separate' }));
    await user.click(screen.getByRole('radio', { name: 'General' }));

    await waitFor(() => expect(screen.queryByRole('button', { name: 'Remove alice' })).not.toBeInTheDocument());
    await user.click(await screen.findByRole('switch', { name: 'Windows sign-in' }));
    const card = screen.getByRole('switch', { name: 'Windows sign-in' }).closest('form') as HTMLElement;
    await user.click(within(card).getByRole('button', { name: 'Save' }));

    await waitFor(() =>
      expect(sent('')).toEqual({
        allowed: [{ sid: 'S-1-5-21-1-2-3-1105', access: 'manage' }],
        windowsSignIn: true,
      }),
    );
  });
});

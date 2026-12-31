import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { User } from '../../api/users';
import { installFetch, jsonResponse, renderApp, resetLocation } from '../../test/helpers';

function person(overrides: Partial<User> & Pick<User, 'id' | 'name'>): User {
  return {
    username: overrides.name,
    domainName: null,
    proxyName: null,
    access: 'read',
    ownAccess: 'read',
    enabled: true,
    hasPassword: true,
    lastSignInAt: null,
    isLastAdmin: false,
    ...overrides,
  };
}

const OWNER = person({ id: 1, name: 'owner', access: 'admin', ownAccess: 'admin', isLastAdmin: true });
const KID = person({ id: 2, name: 'kid' });
const ALICE = person({
  id: 3,
  name: 'alice',
  username: null,
  domainName: 'alice',
  access: 'manage',
  ownAccess: null,
  hasPassword: false,
});
const LINK = { url: '/login/password?token=abc', expiresAt: '2026-01-08T00:00:00Z' };

let writes: { path: string; method: string; body: unknown }[];
let answers: Record<string, () => Response>;

beforeEach(() => {
  resetLocation('/settings/users');
  writes = [];
  answers = {};
  Element.prototype.scrollIntoView = vi.fn();
  installFetch(async (url, init) => {
    const path = new URL(url, 'http://localhost').pathname;
    const method = init?.method ?? 'GET';
    const input = vi.mocked(fetch).mock.calls.at(-1)?.[0];
    const text =
      input instanceof Request ? await input.clone().text() : typeof init?.body === 'string' ? init.body : '';

    if (method !== 'GET') {
      writes.push({ path, method, body: text === '' ? null : JSON.parse(text) });
    }

    const own = answers[`${method} ${path}`];

    if (own !== undefined) {
      return own();
    }

    if (path === '/api/v1/user') {
      return jsonResponse([OWNER, KID, ALICE]);
    }

    if (path === '/api/v1/config/domain-sign-in') {
      return jsonResponse({ connected: true, allowed: [], hosts: [] });
    }

    if (path === '/api/v1/config/domain-sign-in/directory') {
      return jsonResponse([{ sid: 'S-1-5-21-9', name: 'bob', fullName: null, kind: 'user' }]);
    }

    return new Response(null, { status: 404 });
  });
});

afterEach(() => {
  vi.unstubAllGlobals();
});

async function row(name: string) {
  return within((await screen.findByRole('button', { name: `Actions for ${name}` })).closest('tr') as HTMLElement);
}

describe('Settings → Users', () => {
  it('shows how each person gets in, and keeps the last Admin as they are', async () => {
    const user = userEvent.setup();
    renderApp();

    const owner = await row('owner');
    expect(owner.getByText('Local')).toBeInTheDocument();
    expect(owner.getByRole('combobox', { name: 'Access, owner' })).toBeDisabled();
    expect(owner.getByRole('switch', { name: 'Enabled, owner' })).toBeDisabled();
    await user.click(owner.getByRole('button', { name: 'Actions for owner' }));
    expect(screen.getByRole('menuitem', { name: 'Remove…' })).toBeDisabled();

    const alice = await row('alice');
    expect(alice.getByText('Domain')).toBeInTheDocument();
    expect(alice.queryByText('Local')).not.toBeInTheDocument();
    expect(alice.getByRole('combobox', { name: 'Access, alice' })).toHaveValue('From list');
    expect(alice.getByText('Manage', { selector: '.mantine-Badge-label' })).toBeInTheDocument();
  });

  it('changes the level of a domain user', async () => {
    const user = userEvent.setup();
    answers['PUT /api/v1/user/3'] = () => jsonResponse(ALICE);
    renderApp();

    await user.click((await row('alice')).getByRole('combobox', { name: 'Access, alice' }));
    await user.click(screen.getByRole('option', { name: 'Admin' }));
    await waitFor(() => expect(writes.at(-1)).toMatchObject({ path: '/api/v1/user/3', body: { access: 'admin' } }));
  });

  it('adds a user and shows the password link until Done', async () => {
    const user = userEvent.setup();
    answers['POST /api/v1/user'] = () => jsonResponse({ user: person({ id: 4, name: 'new' }), passwordLink: LINK });
    renderApp();

    await user.click(await screen.findByRole('button', { name: 'Add user' }));
    const dialog = within(await screen.findByRole('dialog'));
    await user.type(dialog.getByLabelText('Username'), 'new');
    await user.click(dialog.getByRole('button', { name: 'Add' }));

    expect(await screen.findByLabelText('new')).toHaveValue(`${window.location.origin}${LINK.url}`);
    expect(writes.at(-1)?.body).toEqual({ username: 'new', access: 'read' });

    // A click beside the dialog leaves the link where it is.
    await user.click(document.querySelector('.mantine-Modal-overlay') as HTMLElement);
    expect(screen.getByLabelText('new')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Done' }));
    expect(screen.queryByLabelText('new')).not.toBeInTheDocument();
  });

  it('says why a change was refused', async () => {
    const user = userEvent.setup();
    answers['PUT /api/v1/user/2'] = () => jsonResponse({ title: 'Require the login everywhere first.' }, 409);
    renderApp();

    await user.click((await row('kid')).getByRole('switch', { name: 'Enabled, kid' }));

    expect(await screen.findByText('Require the login everywhere first.')).toBeInTheDocument();
  });

  it('merges a user with a domain account, keeping the password', async () => {
    const user = userEvent.setup();
    answers['POST /api/v1/user/2/domain'] = () => jsonResponse(KID);
    renderApp();

    await user.click((await row('kid')).getByRole('button', { name: 'Actions for kid' }));
    await user.click(await screen.findByRole('menuitem', { name: 'Merge with domain account…' }));
    const dialog = within(await screen.findByRole('dialog'));
    expect(dialog.getByRole('switch', { name: 'Keep Wondarr password' })).toBeChecked();
    await user.click(dialog.getByRole('combobox', { name: 'Domain account' }));
    await user.click(await screen.findByRole('option', { name: 'bob' }));

    // There is one to pick, so the list goes and stays away.
    await waitFor(() => expect(screen.queryByRole('option')).not.toBeInTheDocument());
    await user.click(dialog.getByRole('combobox', { name: 'Domain account' }));
    expect(screen.queryByRole('option')).not.toBeInTheDocument();
    await user.tab();
    await user.click(document.querySelector('[role="dialog"] .mantine-Pill-remove') as HTMLElement);
    expect(screen.queryByRole('option')).not.toBeInTheDocument();

    // Without a pick it opens again.
    await user.click(dialog.getByRole('combobox', { name: 'Domain account' }));
    await user.click(await screen.findByRole('option', { name: 'bob' }));
    await user.click(dialog.getByRole('button', { name: 'Merge' }));

    await waitFor(() => expect(writes.at(-1)?.body).toEqual({ sid: 'S-1-5-21-9', keepPassword: true }));
  });

  it('warns what goes with a removed user', async () => {
    const user = userEvent.setup();
    answers['DELETE /api/v1/user/2'] = () => new Response(null, { status: 204 });
    renderApp();

    await user.click((await row('kid')).getByRole('button', { name: 'Actions for kid' }));
    await user.click(await screen.findByRole('menuitem', { name: 'Remove…' }));
    const dialog = within(await screen.findByRole('dialog'));
    expect(dialog.getByText('Their requests are removed too.')).toBeInTheDocument();
    await user.click(dialog.getByRole('button', { name: 'Remove' }));

    await waitFor(() => expect(writes.at(-1)).toMatchObject({ path: '/api/v1/user/2', method: 'DELETE' }));
  });
});

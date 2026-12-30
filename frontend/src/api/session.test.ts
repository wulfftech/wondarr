import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createTestConfig, installFetch, jsonResponse } from '../test/helpers';
import { createApiClient } from './client';

const reload = vi.fn();
const original = window.location;

beforeEach(() => {
  reload.mockReset();
  // jsdom's own location cannot be spied on.
  Object.defineProperty(window, 'location', {
    configurable: true,
    value: Object.assign(new URL(original.href), { reload }),
  });
});

afterEach(() => {
  Object.defineProperty(window, 'location', { configurable: true, value: original });
  vi.unstubAllGlobals();
});

/** The API refuses everything; `initialize.json` answers `bootstrap`. */
function refuse(bootstrap: number) {
  return installFetch((url) => (url.endsWith('initialize.json') ? jsonResponse({}, bootstrap) : jsonResponse({}, 401)));
}

function checks(mock: ReturnType<typeof installFetch>): number {
  return mock.calls.filter((call) => call.url.endsWith('initialize.json')).length;
}

describe('the session', () => {
  it('is what a request goes out on, never the API key', async () => {
    const mock = installFetch(() => jsonResponse([]));

    await createApiClient(createTestConfig()).GET('/api/v1/health');

    const headers = new Headers(mock.calls[0]?.init?.headers);
    expect(headers.get('X-Wondarr-Client')).toBe('test-client-token');
    expect(headers.get('X-Api-Key')).toBeNull();
  });

  it('reloads the page once when it has ended, however many requests were refused', async () => {
    const mock = refuse(401);
    const client = createApiClient(createTestConfig());

    await Promise.all([client.GET('/api/v1/health'), client.GET('/api/v1/command'), client.GET('/api/v1/log/file')]);

    await vi.waitFor(() => expect(reload).toHaveBeenCalledTimes(1));
    expect(checks(mock)).toBe(1);
  });

  it('stays on the page and takes a new token when only the token had ended', async () => {
    const mock = installFetch((url) =>
      url.endsWith('initialize.json') ? jsonResponse({ clientToken: 'fresh' }) : jsonResponse({}, 401),
    );
    const client = createApiClient(createTestConfig());

    await client.GET('/api/v1/health');
    await vi.waitFor(() => expect(checks(mock)).toBe(1));

    await vi.waitFor(async () => {
      await client.GET('/api/v1/health');
      expect(new Headers(mock.calls.at(-1)?.init?.headers).get('X-Wondarr-Client')).toBe('fresh');
    });
    expect(reload).not.toHaveBeenCalled();
  });
});

import { MantineProvider } from '@mantine/core';
import { render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiContext, buildApiContext } from '../api/context';
import { createTestConfig, installFetch, type FetchHandler } from '../test/helpers';
import { ApiImage } from './ApiImage';

const revoke = vi.fn<(url: string) => void>();

beforeEach(() => {
  // jsdom has no object URLs.
  URL.createObjectURL = vi.fn(() => 'blob:picture');
  URL.revokeObjectURL = revoke;
});

afterEach(() => {
  vi.unstubAllGlobals();
});

function show(handler: FetchHandler) {
  const mock = installFetch(handler);
  const view = render(
    <MantineProvider>
      <ApiContext value={buildApiContext(createTestConfig())}>
        <ApiImage path="/api/v1/artist/7/image" pending={<p>Loading</p>} fallback={<p>No picture</p>} />
      </ApiContext>
    </MantineProvider>,
  );

  return { mock, view };
}

describe('ApiImage', () => {
  it('asks for the picture on the session, and lets go of it when it leaves the page', async () => {
    const { mock, view } = show(() => new Response('picture'));

    expect(screen.getByText('Loading')).toBeInTheDocument();
    await waitFor(() => expect(view.container.querySelector('img')?.src).toBe('blob:picture'));
    expect(new Headers(mock.calls[0]?.init?.headers).get('X-Wondarr-Client')).toBe('test-client-token');

    view.unmount();
    expect(revoke).toHaveBeenCalledWith('blob:picture');
  });

  it('shows the fallback when there is no picture', async () => {
    show(() => new Response('', { status: 404 }));

    expect(await screen.findByText('No picture')).toBeInTheDocument();
  });
});

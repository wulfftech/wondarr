import { MantineProvider } from '@mantine/core';
import { MutationCache, QueryCache, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { useState } from 'react';
import { theme } from '../theme/theme';
import { onApiError } from './api';
import { RequestApp } from './RequestApp';

/** The request page with its theme and query cache. A call that finds the session ended shows the sign-in. */
export function RequestRoot({ env }: { env?: 'default' | 'test' }) {
  const [queryClient] = useState(() => {
    const client: QueryClient = new QueryClient({
      queryCache: new QueryCache({ onError: (error) => onApiError(client, error) }),
      mutationCache: new MutationCache({ onError: (error) => onApiError(client, error) }),
      defaultOptions: { queries: { retry: false } },
    });

    return client;
  });

  return (
    <MantineProvider theme={theme} defaultColorScheme="auto" env={env}>
      <QueryClientProvider client={queryClient}>
        <RequestApp />
      </QueryClientProvider>
    </MantineProvider>
  );
}

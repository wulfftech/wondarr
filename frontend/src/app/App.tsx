import { MantineProvider } from '@mantine/core';
import { Notifications } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { useMemo, useState, type ReactNode } from 'react';
import { createBrowserRouter, Navigate, RouterProvider, type RouteObject } from 'react-router';
import type { AccessLevel } from '../api/access';
import { ApiProvider } from '../api/ApiProvider';
import type { AppConfig } from '../api/bootstrap';
import { MyRequestApiProvider } from '../api/myRequests';
import { AppLayout } from '../components/AppLayout';
import { RequireAccess } from '../components/RequireAccess';
import { ActivityPage } from '../pages/ActivityPage';
import { AddSongsPage } from '../pages/AddSongsPage';
import { LibraryPage } from '../pages/LibraryPage';
import { MatchQueuePage } from '../pages/MatchQueuePage';
import { NotFoundPage } from '../pages/NotFoundPage';
import { RequestMusicPage } from '../pages/RequestMusicPage';
import { RequestsPage } from '../pages/RequestsPage';
import { SettingsPage } from '../pages/SettingsPage';
import { SongPage } from '../pages/SongPage';
import { BackupPage } from '../pages/system/BackupPage';
import { LogsPage } from '../pages/system/LogsPage';
import { StatusPage } from '../pages/system/StatusPage';
import { TasksPage } from '../pages/system/TasksPage';
import { UpdatesPage } from '../pages/system/UpdatesPage';
import { UnresolvedPage } from '../pages/UnresolvedPage';
import { DiscoverPage } from '../pages/DiscoverPage';
import { WantedPage } from '../pages/WantedPage';
import { theme } from '../theme/theme';
import { EventStreamStatusContext, useEventStream } from './signalr';

/** The pages under a path, open to `level` and above. */
function guarded(level: AccessLevel, element: ReactNode, ...paths: string[]): RouteObject[] {
  return paths.map((path) => ({ path, element: <RequireAccess level={level}>{element}</RequireAccess> }));
}

const ROUTES: RouteObject[] = [
  {
    path: '/',
    element: <AppLayout />,
    children: [
      { index: true, element: <Navigate to="/library" replace /> },
      { path: 'library', element: <LibraryPage /> },
      { path: 'song/:id', element: <SongPage /> },
      { path: 'request-music', element: <RequestMusicPage /> },
      ...guarded('manage', <AddSongsPage />, 'add'),
      ...guarded('manage', <UnresolvedPage />, 'add/unresolved'),
      ...guarded('manage', <DiscoverPage />, 'discover', 'discover/:songId'),
      ...guarded('manage', <MatchQueuePage />, 'match'),
      ...guarded('manage', <WantedPage />, 'wanted', 'wanted/:tab'),
      ...guarded('manage', <RequestsPage />, 'requests', 'requests/:tab'),
      ...guarded('manage', <ActivityPage />, 'activity', 'activity/:tab'),
      ...guarded('admin', <SettingsPage />, 'settings', 'settings/:section'),
      ...guarded('admin', <StatusPage />, 'system/status'),
      ...guarded('admin', <UpdatesPage />, 'system/updates'),
      ...guarded('admin', <TasksPage />, 'system/tasks'),
      ...guarded('admin', <BackupPage />, 'system/backup'),
      ...guarded('admin', <LogsPage />, 'system/logs'),
      { path: '*', element: <NotFoundPage /> },
    ],
  },
];

/**
 * The whole shell. Everything under the router reads its API client from `ApiProvider`, so no page
 * builds a URL of its own and the URL base keeps working.
 */
export function App({ config, env }: { config: AppConfig; env?: 'default' | 'test' }) {
  const [queryClient] = useState(
    () =>
      new QueryClient({
        defaultOptions: {
          queries: {
            retry: false,
            refetchOnWindowFocus: false,
          },
        },
      }),
  );

  const router = useMemo(
    () => createBrowserRouter(ROUTES, { basename: config.urlBase === '' ? '/' : config.urlBase }),
    [config.urlBase],
  );

  const streamConnected = useEventStream(config, queryClient);

  return (
    <MantineProvider theme={theme} defaultColorScheme="auto" env={env}>
      <Notifications />
      <ApiProvider config={config}>
        <QueryClientProvider client={queryClient}>
          <EventStreamStatusContext.Provider value={streamConnected}>
            <MyRequestApiProvider>
              <RouterProvider router={router} />
            </MyRequestApiProvider>
          </EventStreamStatusContext.Provider>
        </QueryClientProvider>
      </ApiProvider>
    </MantineProvider>
  );
}

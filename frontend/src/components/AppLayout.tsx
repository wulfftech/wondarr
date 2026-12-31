import {
  ActionIcon,
  AppShell,
  Badge,
  Burger,
  Group,
  Image,
  NavLink as MantineNavLink,
  Text,
  Tooltip,
  useMantineColorScheme,
  VisuallyHidden,
} from '@mantine/core';
import { useDisclosure } from '@mantine/hooks';
import {
  Activity,
  Archive,
  Download,
  GitMerge,
  HeartPulse,
  Inbox,
  Library,
  Moon,
  Music,
  Plus,
  Radio,
  ScrollText,
  Server,
  Settings,
  Star,
  Sun,
  Timer,
  WifiOff,
} from 'lucide-react';
import { useEffect, useState } from 'react';
import { NavLink, Outlet, useLocation } from 'react-router';
import { useEventStreamConnected } from '../app/signalr';
import { useAccess } from '../api/access';
import { useAppConfig } from '../api/context';
import { useHealth } from '../api/hooks';
import { useMusicVideoMatchSummary } from '../api/musicVideoMatch';
import { useMusicVideosEnabled } from '../api/musicVideos';
import { useMatchQueueTotal } from '../api/references';
import { useRequestStatus } from '../api/requests';
import { isProblem } from '../api/types';
import { useMe } from '../request/api';
import iconUrl from '../../public/icon.svg';
import { FeedbackButton } from './FeedbackButton';
import { UpdateBadge } from './UpdateBadge';
import { UserMenu } from './UserMenu';

/** `level` is the lowest that sees the item. */
const NAV_ITEMS = [
  { to: '/library', match: ['/library', '/song'], label: 'Library', icon: Library, level: 'read' },
  { to: '/request-music', match: ['/request-music'], label: 'Request', icon: Music, level: 'read' },
  { to: '/add', match: ['/add'], label: 'Add songs', icon: Plus, level: 'manage' },
  { to: '/wanted', match: ['/wanted'], label: 'Wanted', icon: Star, level: 'manage' },
  { to: '/discover', match: ['/discover'], label: 'Discover', icon: Radio, level: 'manage' },
  { to: '/match', match: ['/match'], label: 'Match', icon: GitMerge, level: 'manage' },
  { to: '/requests', match: ['/requests'], label: 'Requests', icon: Inbox, level: 'manage' },
  { to: '/activity', match: ['/activity'], label: 'Activity', icon: Activity, level: 'manage' },
  { to: '/settings', match: ['/settings'], label: 'Settings', icon: Settings, level: 'admin' },
] as const;

/** Under System, which opens by itself while one of them is on screen. */
const SYSTEM_ITEMS = [
  { to: '/system/status', match: ['/system/status'], label: 'Status', icon: HeartPulse },
  { to: '/system/updates', match: ['/system/updates'], label: 'Updates', icon: Download },
  { to: '/system/tasks', match: ['/system/tasks'], label: 'Tasks', icon: Timer },
  { to: '/system/backup', match: ['/system/backup'], label: 'Backup', icon: Archive },
  { to: '/system/logs', match: ['/system/logs'], label: 'Logs', icon: ScrollText },
] as const;

/** Whether the page at `pathname` belongs to a menu item. */
function isOpen(pathname: string, match: readonly string[]): boolean {
  return match.some((prefix) => pathname === prefix || pathname.startsWith(`${prefix}/`));
}

/** The count of health checks that are not `ok`, or `null` while the list is unknown. */
function useProblemCount(ask: boolean): number | null {
  const health = useHealth(ask);

  return health.data === undefined ? null : health.data.filter(isProblem).length;
}

function HealthBadge({ count }: { count: number }) {
  const label = count === 1 ? '1 health issue' : `${count} health issues`;

  return (
    <Tooltip label={label}>
      <Badge color={count === 0 ? 'green' : 'red'} variant="light" aria-label={label}>
        {count}
      </Badge>
    </Tooltip>
  );
}

function ColorSchemeToggle() {
  const { colorScheme, setColorScheme } = useMantineColorScheme();
  const isDark = colorScheme === 'dark';

  return (
    <Tooltip label={isDark ? 'Switch to the light theme' : 'Switch to the dark theme'}>
      <ActionIcon
        variant="default"
        size="lg"
        aria-label="Toggle the colour scheme"
        onClick={() => setColorScheme(isDark ? 'light' : 'dark')}
      >
        {isDark ? <Sun size={16} /> : <Moon size={16} />}
      </ActionIcon>
    </Tooltip>
  );
}

const DISCONNECTED_MESSAGE = 'Live updates disconnected — reconnecting…';

/** A blip shorter than this is not worth a badge. */
const DISCONNECTED_GRACE_MS = 2000;

/** `active`, but only once it has stayed true for `delayMs`; false again the moment it stops. */
function useAfterGrace(active: boolean, delayMs: number): boolean {
  const [elapsed, setElapsed] = useState(false);

  useEffect(() => {
    if (!active) {
      return undefined;
    }

    const timer = setTimeout(() => setElapsed(true), delayMs);

    return () => {
      clearTimeout(timer);
      setElapsed(false);
    };
  }, [active, delayMs]);

  return active && elapsed;
}

/** What the Match badge counts, split: the reference files to review and the music videos that fit more than one song. */
function matchBadgeLabel(files: number, videos: number): string {
  const parts = [
    files > 0 ? `${String(files)} music ${files === 1 ? 'file' : 'files'}` : null,
    videos > 0 ? `${String(videos)} music ${videos === 1 ? 'video' : 'videos'}` : null,
  ].filter((part) => part !== null);

  return `${String(files + videos)} to review: ${parts.join(', ')}`;
}

/** The *arr shell: a fixed navbar, a header with the instance name, health, feedback, theme and the user menu. */
export function AppLayout() {
  const { instanceName } = useAppConfig();
  const { level, can } = useAccess();
  const manages = can('manage');
  const admin = can('admin');
  const problemCount = useProblemCount(admin);
  const matchTotal = useMatchQueueTotal(manages);
  const videosEnabled = useMusicVideosEnabled(manages);
  const videoSummary = useMusicVideoMatchSummary(videosEnabled);
  // Unmatched videos are not in the library, so there is nothing to do for them: only the ambiguous ones count.
  const videoAmbiguous = videosEnabled ? Number(videoSummary.data?.ambiguous ?? 0) : 0;
  // Until the summary loads the video count is unknown: no badge (not a partial count) rather than a number that jumps.
  const videosLoading = videosEnabled && videoSummary.data === undefined && !videoSummary.isError;
  const matchBadge = videosLoading ? 0 : (matchTotal ?? 0) + videoAmbiguous;
  const showDisconnected = useAfterGrace(!useEventStreamConnected(), DISCONNECTED_GRACE_MS);
  const requests = useRequestStatus(manages).data;
  // A Read user asks for music inside the app; the call answers 404 while that is switched off.
  const mayRequest = useMe(level === 'read').data != null;
  const pendingRequests = Number(requests?.pending ?? 0);
  const { pathname } = useLocation();
  const [navOpened, { toggle: toggleNav, close: closeNav }] = useDisclosure(false);
  const inSystem = pathname.startsWith('/system/');
  const [systemOpened, setSystemOpened] = useState(inSystem);
  const [wasInSystem, setWasInSystem] = useState(inSystem);

  // Arriving at a System page any other way (a badge, a link) opens the group; leaving keeps it as it is.
  if (inSystem !== wasInSystem) {
    setWasInSystem(inSystem);

    if (inSystem) {
      setSystemOpened(true);
    }
  }

  // Below the breakpoint the navbar covers the page, so every navigation closes it.
  useEffect(() => {
    closeNav();
  }, [pathname, closeNav]);

  return (
    <AppShell
      header={{ height: 56 }}
      navbar={{ width: 220, breakpoint: 'sm', collapsed: { mobile: !navOpened } }}
      padding="md"
    >
      <AppShell.Header>
        <Group h="100%" px="md" justify="space-between" wrap="nowrap">
          <Group gap="sm" wrap="nowrap">
            <Burger opened={navOpened} onClick={toggleNav} hiddenFrom="sm" size="sm" aria-label="Toggle navigation" />
            <Group gap={8} wrap="nowrap">
              <Image src={iconUrl} alt="" w={26} h={26} />
              <Text fw={600}>{instanceName}</Text>
            </Group>
          </Group>
          <Group gap="sm" wrap="nowrap">
            {showDisconnected && (
              <Tooltip label={DISCONNECTED_MESSAGE}>
                {/* The hidden live region below announces it; the badge itself is only for eyes. */}
                <Badge color="yellow" variant="light" leftSection={<WifiOff size={12} />} aria-hidden>
                  <Text span visibleFrom="sm" inherit>
                    {DISCONNECTED_MESSAGE}
                  </Text>
                </Badge>
              </Tooltip>
            )}
            <VisuallyHidden aria-live="polite" role="status">
              {showDisconnected ? DISCONNECTED_MESSAGE : ''}
            </VisuallyHidden>
            {admin && <UpdateBadge />}
            {problemCount !== null && <HealthBadge count={problemCount} />}
            {manages && <FeedbackButton />}
            <ColorSchemeToggle />
            <UserMenu />
          </Group>
        </Group>
      </AppShell.Header>

      <AppShell.Navbar p="xs">
        {NAV_ITEMS.filter((item) => {
          if (item.to === '/request-music') {
            return level === 'read' && mayRequest;
          }

          return can(item.level) && (item.to !== '/requests' || requests?.enabled === true);
        }).map(({ to, match, label, icon: Icon }) => (
          <MantineNavLink
            key={to}
            component={NavLink}
            to={to}
            active={isOpen(pathname, match)}
            label={label}
            // Following the link to the page already open changes no pathname, so close on the tap itself.
            onClick={closeNav}
            leftSection={<Icon size={16} />}
            rightSection={
              label === 'Match' && matchBadge > 0 ? (
                <Badge variant="light" color="yellow" aria-label={matchBadgeLabel(matchTotal ?? 0, videoAmbiguous)}>
                  {matchBadge}
                </Badge>
              ) : label === 'Requests' && pendingRequests > 0 ? (
                <Badge
                  variant="light"
                  color="yellow"
                  aria-label={
                    pendingRequests === 1 ? '1 pending request' : `${String(pendingRequests)} pending requests`
                  }
                >
                  {pendingRequests}
                </Badge>
              ) : undefined
            }
          />
        ))}
        {admin && (
          <MantineNavLink
            component="button"
            type="button"
            label="System"
            leftSection={<Server size={16} />}
            childrenOffset="md"
            opened={systemOpened}
            onChange={setSystemOpened}
          >
            {SYSTEM_ITEMS.map(({ to, match, label, icon: Icon }) => (
              <MantineNavLink
                key={to}
                component={NavLink}
                to={to}
                active={isOpen(pathname, match)}
                label={label}
                onClick={closeNav}
                leftSection={<Icon size={16} />}
              />
            ))}
          </MantineNavLink>
        )}
      </AppShell.Navbar>

      <AppShell.Main>
        <Outlet />
      </AppShell.Main>
    </AppShell>
  );
}

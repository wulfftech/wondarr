import { SegmentedControl, Stack, Title } from '@mantine/core';
import { useNavigate, useParams } from 'react-router';
import { AutopulseSettingsPage } from './settings/AutopulseSettingsPage';
import { DownloadClientsSettingsPage } from './settings/DownloadClientsSettingsPage';
import { GeneralSettingsPage } from './settings/GeneralSettingsPage';
import { ImportListsSettingsPage } from './settings/ImportListsSettingsPage';
import { IndexersSettingsPage } from './settings/IndexersSettingsPage';
import { LibrarySettingsPage } from './settings/LibrarySettingsPage';
import { JellyfinSettingsPage } from './settings/JellyfinSettingsPage';
import { MusicVideoSettingsPage } from './settings/MusicVideoSettingsPage';
import { NavidromeSettingsPage } from './settings/NavidromeSettingsPage';
import { NotificationsSettingsPage } from './settings/NotificationsSettingsPage';
import { PlexSettingsPage } from './settings/PlexSettingsPage';
import { QualityProfilesPage } from './settings/QualityProfilesPage';
import { ReferenceLibrariesPage } from './settings/ReferenceLibrariesPage';
import { RequestSettingsPage } from './settings/RequestSettingsPage';
import { SoulseekSettingsPage } from './settings/SoulseekSettingsPage';
import { UsersSettingsPage } from './settings/UsersSettingsPage';
import { YouTubeSettingsPage } from './settings/YouTubeSettingsPage';

/** The Settings sections, and the route segment each one owns. */
type SettingsSection =
  | 'general'
  | 'users'
  | 'profiles'
  | 'library'
  | 'references'
  | 'soulseek'
  | 'youtube'
  | 'musicvideos'
  | 'indexers'
  | 'downloadclients'
  | 'plex'
  | 'jellyfin'
  | 'navidrome'
  | 'autopulse'
  | 'importlists'
  | 'notifications'
  | 'requests';

const SECTIONS: { value: SettingsSection; label: string }[] = [
  { value: 'general', label: 'General' },
  { value: 'users', label: 'Users' },
  { value: 'profiles', label: 'Quality profiles' },
  { value: 'library', label: 'Library' },
  { value: 'references', label: 'Reference libraries' },
  { value: 'soulseek', label: 'Soulseek' },
  { value: 'youtube', label: 'YouTube' },
  { value: 'musicvideos', label: 'Music videos' },
  { value: 'indexers', label: 'Indexers' },
  { value: 'downloadclients', label: 'Download clients' },
  { value: 'plex', label: 'Plex' },
  { value: 'jellyfin', label: 'Jellyfin' },
  { value: 'navidrome', label: 'Navidrome' },
  { value: 'autopulse', label: 'autopulse' },
  { value: 'importlists', label: 'Import lists' },
  { value: 'notifications', label: 'Notifications' },
  { value: 'requests', label: 'Requests' },
];

/** Settings: the quality profiles, the library the songs are filed in, and the bundled slskd. */
export function SettingsPage() {
  const { section } = useParams();
  const navigate = useNavigate();
  const active: SettingsSection = SECTIONS.some((candidate) => candidate.value === section)
    ? (section as SettingsSection)
    : 'general';

  return (
    <Stack gap="lg">
      <Title order={2}>Settings</Title>

      <SegmentedControl
        value={active}
        onChange={(value) => {
          void navigate(`/settings/${value}`);
        }}
        data={SECTIONS}
        // Every section stays in reach: on one line the last ones are cut off below about 1700 px.
        style={{ flexWrap: 'wrap', alignSelf: 'flex-start' }}
      />

      {active === 'general' && <GeneralSettingsPage />}
      {active === 'users' && <UsersSettingsPage />}
      {active === 'profiles' && <QualityProfilesPage />}
      {active === 'library' && <LibrarySettingsPage />}
      {active === 'references' && <ReferenceLibrariesPage />}
      {active === 'soulseek' && <SoulseekSettingsPage />}
      {active === 'youtube' && <YouTubeSettingsPage />}
      {active === 'musicvideos' && <MusicVideoSettingsPage />}
      {active === 'indexers' && <IndexersSettingsPage />}
      {active === 'downloadclients' && <DownloadClientsSettingsPage />}
      {active === 'plex' && <PlexSettingsPage />}
      {active === 'jellyfin' && <JellyfinSettingsPage />}
      {active === 'navidrome' && <NavidromeSettingsPage />}
      {active === 'autopulse' && <AutopulseSettingsPage />}
      {active === 'importlists' && <ImportListsSettingsPage />}
      {active === 'notifications' && <NotificationsSettingsPage />}
      {active === 'requests' && <RequestSettingsPage />}
    </Stack>
  );
}

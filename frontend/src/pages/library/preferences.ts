import { useState } from 'react';

/** What the Library page remembers per browser. Storage can throw (blocked, full), so every access is guarded. */

const VIEW_KEY = 'wondarr.library.view';
const GROUP_BY_ARTIST_KEY = 'wondarr.library.groupByArtist';
const PREFER_LOCAL_KEY = 'wondarr.library.preferLocalArt';

/** The two ways to see the library. */
export type LibraryView = 'list' | 'posters';

/** True when `value` names a view. */
export function isLibraryView(value: string | null | undefined): value is LibraryView {
  return value === 'list' || value === 'posters';
}

function readItem(key: string): string | null {
  try {
    return localStorage.getItem(key);
  } catch {
    return null;
  }
}

function writeItem(key: string, value: string): void {
  try {
    localStorage.setItem(key, value);
  } catch {
    // Storage can be blocked; the choice then lasts until the page is left.
  }
}

/** The view last chosen with the switch, or the list when none was. */
export function readRememberedView(): LibraryView {
  const stored = readItem(VIEW_KEY);

  return isLibraryView(stored) ? stored : 'list';
}

/** Remembers the view the switch was set to. */
export function rememberView(view: LibraryView): void {
  writeItem(VIEW_KEY, view);
}

/** A yes/no choice kept in storage, `fallback` until one has been made. */
function useStoredFlag(key: string, fallback: boolean): [boolean, (value: boolean) => void] {
  const [flag, setFlag] = useState<boolean>(() => {
    const stored = readItem(key);

    return stored === null ? fallback : stored === '1';
  });

  return [
    flag,
    (value) => {
      setFlag(value);
      writeItem(key, value ? '1' : '0');
    },
  ];
}

/** Whether the song list is grouped under a heading per artist. Off until switched on. */
export function useGroupByArtist(): [boolean, (value: boolean) => void] {
  return useStoredFlag(GROUP_BY_ARTIST_KEY, false);
}

/** Whether the posters prefer art beside the music to Deezer's photo. On until switched off. */
export function usePreferLocalCovers(): [boolean, (value: boolean) => void] {
  return useStoredFlag(PREFER_LOCAL_KEY, true);
}

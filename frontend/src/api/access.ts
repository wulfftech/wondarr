import { useAppConfig } from './context';

/** The three access levels (ADR-0017). The server decides; this only keeps the screens to what will be answered. */
export type AccessLevel = 'read' | 'manage' | 'admin';

export const ACCESS_LEVELS: readonly AccessLevel[] = ['read', 'manage', 'admin'];

export const ACCESS_LABELS: Record<AccessLevel, string> = { read: 'Read', manage: 'Manage', admin: 'Admin' };

export const ACCESS_OPTIONS = ACCESS_LEVELS.map((value) => ({ value, label: ACCESS_LABELS[value] }));

export function isAccessLevel(value: unknown): value is AccessLevel {
  return ACCESS_LEVELS.includes(value as AccessLevel);
}

/** Whether `level` is at least `needed`. */
export function allows(level: AccessLevel, needed: AccessLevel): boolean {
  return ACCESS_LEVELS.indexOf(level) >= ACCESS_LEVELS.indexOf(needed);
}

/** What the signed-in person may do. */
export function useAccess(): { level: AccessLevel; can: (needed: AccessLevel) => boolean } {
  const level = useAppConfig().user.access;

  return { level, can: (needed) => allows(level, needed) };
}

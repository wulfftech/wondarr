import type { ReactNode } from 'react';
import { Navigate } from 'react-router';
import { useAccess, type AccessLevel } from '../api/access';

/** A page above the signed-in level goes to the library instead, before it asks the server anything. */
export function RequireAccess({ level, children }: { level: AccessLevel; children: ReactNode }) {
  const { can } = useAccess();

  return can(level) ? children : <Navigate to="/library" replace />;
}

import { createContext } from 'react';

/** The parent servers route already observes Space. The modal shares that
 * status without creating another polling observer. */
export const ServerCreateWorkspace = createContext<{
  available: boolean;
  fetching: boolean;
  retrying: boolean;
  confirmedReads: number;
  retry: () => void;
  spaceId?: string;
  viewerId?: string;
}>({ available: false, fetching: false, retrying: false, confirmedReads: 0, retry: () => undefined });

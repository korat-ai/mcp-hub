import { createContext } from 'react';

/** The parent servers route already observes Space. The modal shares that
 * status without creating another polling observer. */
export const ServerCreateWorkspace = createContext<{
  available: boolean;
  spaceId?: string;
  viewerId?: string;
}>({ available: false });

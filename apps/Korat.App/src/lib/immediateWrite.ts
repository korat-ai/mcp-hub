import { onlineManager } from '@tanstack/react-query';

export class WriteOfflineError extends Error {}

// An owner decision belongs to the identity and target visible at click time.
// TanStack's default offline queue can replay it after either has changed.
// Reject offline before mutationFn, and never defer or retry a write implicitly.
export const immediateWrite = {
  networkMode: 'always',
  retry: false,
  onMutate() {
    if (!onlineManager.isOnline()) throw new WriteOfflineError('Connection unavailable');
  },
} as const;

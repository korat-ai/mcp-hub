import { useState } from 'react';
import { isDefinitionChanged, type useApproveRequest } from '@/hooks/useApproveRequest';
import type { ServerDefinitionDto } from '@/types/api';

/**
 * Holds a pending request at the server definition the owner is reading. A poll that brings
 * another definition does not replace it: `changed` turns on, `shown` keeps the version on screen,
 * and approving has to wait until the owner asks for the current version with `review`.
 */
export function useReviewedRequest<T extends { definition?: ServerDefinitionDto | null }>(
  current: T | undefined,
  approve: ReturnType<typeof useApproveRequest>,
) {
  const [shown, setShown] = useState(current);
  const same = !shown || !current || shown.definition?.digest === current.definition?.digest;
  if (same && current && shown !== current) setShown(current);

  return {
    shown: same ? current ?? shown : shown,
    changed: !same || isDefinitionChanged(approve.error),
    review: () => {
      setShown(current);
      approve.reset();
    },
  };
}

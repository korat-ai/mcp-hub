import { useEffect, useRef } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { getLocale } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { api, ApiError, getIdValue } from '@/lib/api';
import { httpMcpServerErrorKey, settingsNotSaved, type ServerMessageKey } from '@/lib/httpMcpServer';
import { immediateWrite, WriteOfflineError } from '@/lib/immediateWrite';
import { spaceQueryOptions } from '@/lib/queries/space';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';
import type { PatchHttpMcpServerRequest } from '@/types/mcpServers';

interface EditArgs {
  serverId: string;
  displayName: string;
  changes: PatchHttpMcpServerRequest;
}

/** Why saving failed. Without a clear refusal some of the changes may have been saved. */
export function editFailure(error: unknown): ServerMessageKey {
  if (error instanceof WriteOfflineError) return 'saveOffline';
  const refusal = httpMcpServerErrorKey(error);
  if (refusal === 'unauthorized' || error instanceof ApiError && (error.status === 404 || error.status === 429)) return 'saveFailed';
  return refusal === undefined || refusal === 'invalid' ? 'saveUnconfirmed' : refusal;
}

export function useEditHttpMcpServer(deliverResult: (deliver: () => void) => () => void) {
  const qc = useQueryClient();
  // The open form explains a failure itself, and a message at the bottom would cover that on a phone.
  const formOpen = useRef(false);
  useEffect(() => {
    formOpen.current = true;
    return () => { formOpen.current = false; };
  }, []);
  // A change of the connection also suspends permissions and closes sessions.
  const refresh = () => {
    qc.invalidateQueries({ queryKey: queryKeys.space.all });
    qc.invalidateQueries({ queryKey: queryKeys.grants.all });
    qc.invalidateQueries({ queryKey: queryKeys.sessions.all });
  };
  return useMutation({
    ...immediateWrite,
    mutationFn: async ({ serverId, changes }: EditArgs) => {
      const answer = await api.mcpServers.patch(serverId, changes);
      return { answer, notSaved: settingsNotSaved(changes, answer) };
    },
    onSuccess: ({ answer, notSaved }, { serverId }) => {
      const { displayName, status, remoteUrl, authMode, authHeaderName, hasSecret, secretHint, connect } = answer;
      deliverResult(() => {
        qc.setQueryData(spaceQueryOptions().queryKey, (space) => space && {
          ...space,
          mcpServers: space.mcpServers.map((server) => getIdValue(server.id) !== serverId ? server
            : { ...server, displayName, status, remoteUrl, authMode, authHeaderName, hasSecret, secretHint }),
        });
        refresh();
        const t = serversMessages[getLocale()];
        // The form goes on to the sign-in, or says why it did not start.
        if (notSaved.length === 0 && !connect) toastReceipt('good', t.saved, displayName);
        else if (!formOpen.current) toastReceipt('bad', notSaved.length > 0 ? t.savedPartly : t.signInUnfinished, displayName);
      });
    },
    onError: (error, { displayName }) => {
      const reason = editFailure(error);
      const needsRefresh = reason === 'saveUnconfirmed' || error instanceof ApiError && error.status === 404;
      deliverResult(() => {
        if (needsRefresh) refresh();
        if (formOpen.current) return;
        const t = serversMessages[getLocale()];
        toastReceipt('bad', reason === 'saveUnconfirmed' ? t.saveUnconfirmedShort : t.saveFailed, displayName);
      });
    },
    // The variables can hold a secret. They must not stay in the cache after the form is closed.
    gcTime: 0,
  });
}

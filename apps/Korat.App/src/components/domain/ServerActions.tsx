// ServerActions — the server action control (spec 021 Layer 3; Increment 2 adds NeedsReauth):
//   Available   → Disable    (reversible, but it closes open sessions: confirm dialog)
//   Disabled    → Enable     (reversible, no confirm)
//   NeedsReauth → Reconnect  (starts a fresh oauth authorize round trip — full-page redirect)
//   Unavailable → Delete     (destructive, confirm dialog — purges an orphan
//                             server whose publishing node is gone for good)
// `deletable` offers Delete in every state. An http_cloud server never becomes Unavailable by
// itself, so without it a wrong or unneeded one could not be removed at all.
//
// Shared between servers.tsx (list row) and servers.$serverId.tsx (detail
// header) so the availability→action mapping, the per-server isPending
// derivation (`mutation.variables?.serverId === serverId`, since the caller
// passes one shared mutation instance across every row), and the
// delete→ConfirmDialog wiring live in exactly one place.
import { useState } from 'react';
import { formatMessage, useMessages } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { Button } from '@/components/ui/button';
import { ConfirmDialog } from '@/components/domain/ConfirmDialog';
import type { ServerAvailability } from '@/lib/presence';
import { unfinishedTeardown } from '@/lib/api';
import type { useDisableServer } from '@/hooks/useDisableServer';
import type { useEnableServer } from '@/hooks/useEnableServer';
import type { useDeleteServer } from '@/hooks/useDeleteServer';
import type { useReconnectServer } from '@/hooks/useReconnectServer';

interface Props {
  serverId: string;
  displayName: string;
  availability: ServerAvailability;
  disable: ReturnType<typeof useDisableServer>;
  enable: ReturnType<typeof useEnableServer>;
  deleteSrv: ReturnType<typeof useDeleteServer>;
  reconnect: ReturnType<typeof useReconnectServer>;
  /** Offer Delete next to the action for the current state, whatever that state is. */
  deletable?: boolean;
  /** Called after a successful delete — e.g. the detail page navigates back to /servers. */
  onDeleted?: () => void;
}

export function ServerActions(props: Props) {
  return <ServerSwitch key={props.serverId} {...props} />;
}

/**
 * Disabling can succeed while a session is not confirmed as closed. The dialog and the way back to
 * it must then outlive the change to Disabled, so both are kept here and not with the buttons.
 */
function ServerSwitch(props: Props) {
  const { serverId, displayName, availability, disable } = props;
  const t = useMessages(serversMessages);
  const [asking, setAsking] = useState(false);
  /** The explanation of the hub, empty when it gave none. */
  const [unfinished, setUnfinished] = useState<string>();
  const [known, setKnown] = useState(availability);
  const pending = disable.isPending && disable.variables?.serverId === serverId;

  if (availability !== known) {
    setKnown(availability);
    if (availability !== 'Disabled') setUnfinished(undefined);
  }
  if (asking && !pending && availability !== 'Available' && !(availability === 'Disabled' && unfinished !== undefined)) {
    setAsking(false);
  }

  return (
    <>
      {/* A confirmation belongs to one server in its current state. A route change
          or a returning publisher must discard it even if this component is reused. */}
      <ServerActionControls
        key={availability}
        {...props}
        onDisable={() => setAsking(true)}
        unfinished={unfinished !== undefined}
      />

      <ConfirmDialog
        open={asking}
        onOpenChange={setAsking}
        title={formatMessage(t.disableTitle, { name: displayName })}
        description={t.disableDescription}
        confirmLabel={unfinished === undefined ? t.disable : t.retry}
        destructive
        isPending={disable.isPending}
        onConfirm={() => {
          disable.mutate(
            { serverId, displayName },
            {
              onSuccess: () => {
                setAsking(false);
                setUnfinished(undefined);
              },
              onError: (error) => {
                const problem = unfinishedTeardown(error);
                if (problem !== undefined) setUnfinished(problem);
              },
            },
          );
        }}
      >
        <p className="text-sm text-muted-foreground wrap-anywhere">{t.disableEmployees}</p>
        {unfinished !== undefined && !pending && (
          <div role="alert" className="space-y-1 rounded-md border border-destructive/40 bg-destructive/5 px-3 py-2 text-sm wrap-anywhere">
            <p className="font-semibold text-destructive">{t.disableUnfinished}</p>
            {unfinished && <p>{unfinished}</p>}
          </div>
        )}
      </ConfirmDialog>
    </>
  );
}

function ServerActionControls({
  serverId, displayName, availability, disable, enable, deleteSrv, reconnect, deletable, onDeleted,
  onDisable, unfinished,
}: Props & { onDisable: () => void; unfinished: boolean }) {
  const t = useMessages(serversMessages);
  const [confirmDelete, setConfirmDelete] = useState(false);

  const disablePending = disable.isPending && disable.variables?.serverId === serverId;
  const enablePending = enable.isPending && enable.variables?.serverId === serverId;
  const deletePending = deleteSrv.isPending && deleteSrv.variables?.serverId === serverId;
  const reconnectPending = reconnect.isPending && reconnect.variables?.serverId === serverId;
  const anyPending = disablePending || enablePending || deletePending || reconnectPending;

  return (
    <>
      {availability === 'Available' ? (
        <Button
          variant="outline"
          size="sm"
          disabled={anyPending}
          onClick={onDisable}
        >
          {t.disable}
        </Button>
      ) : availability === 'Disabled' ? (
        // Disabled → reversible: bring it back instead of forcing a delete.
        <>
          {unfinished && (
            <Button variant="destructive" size="sm" disabled={anyPending} onClick={onDisable}>
              {t.retry}
            </Button>
          )}
          <Button
            variant="outline"
            size="sm"
            disabled={anyPending}
            onClick={() => enable.mutate({ serverId, displayName })}
          >
            {t.enable}
          </Button>
        </>
      ) : availability === 'NeedsReauth' ? (
        // Increment 2: a pending-consent or refresh-failed oauth server — Reconnect starts a
        // fresh authorize round trip (full-page redirect), never a Delete-by-default like the
        // generic Unavailable branch below.
        <Button
          variant="default"
          size="sm"
          disabled={anyPending}
          onClick={() => reconnect.mutate({ serverId, displayName })}
        >
          {reconnectPending ? t.reconnecting : t.reconnect}
        </Button>
      ) : null}
      {(deletable || availability === 'Unavailable') && (
        // Unavailable (published but node offline/not asserting): offer delete
        // to purge orphan servers (spec 021 Layer 3).
        <Button
          variant="destructive"
          size="sm"
          disabled={anyPending}
          onClick={() => setConfirmDelete(true)}
        >
          {t.delete}
        </Button>
      )}

      <ConfirmDialog
        open={confirmDelete}
        onOpenChange={setConfirmDelete}
        title={formatMessage(t.deleteTitle, { name: displayName })}
        description={t.deleteDescription}
        confirmLabel={t.delete}
        destructive
        isPending={deleteSrv.isPending}
        onConfirm={() => {
          deleteSrv.mutate(
            { serverId, displayName },
            {
              onSuccess: () => {
                setConfirmDelete(false);
                onDeleted?.();
              },
            },
          );
        }}
      />
    </>
  );
}

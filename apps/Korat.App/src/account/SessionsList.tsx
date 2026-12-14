/**
 * SessionsList — display active sessions, badge the current one, and allow
 * revoking any non-current session via a confirmation dialog.
 *
 * Behaviour (spec §3.3, SC-2, SC-3):
 *  - Reads sessions from useSessions (GET /api/auth/sessions).
 *  - The backend marks the caller's own session with `current: true`; this
 *    component badges it "This device" and hides its Revoke button.
 *  - Sign-out of the current device is handled by UserMenu (useSignOut), not here.
 *  - Revoking a non-current session invalidates auth.sessions so the list
 *    refreshes automatically.
 *  - Revoke flows through ConfirmRevokeDialog (no accidental one-click revoke).
 *  - A failed revoke surfaces an inline error inside the dialog; the dialog
 *    stays open so the user can retry or cancel.
 *  - A failed sessions load shows an error message instead of pulsing forever.
 */
import { AccountReadPaused } from '@/account/AccountReadPaused';
import { useState } from 'react';
import { useSessions, useRevokeSession, useRevokeOtherSessions } from '@/account/hooks';
import { ConfirmRevokeDialog } from '@/account/ConfirmRevokeDialog';
import { Badge } from '@/components/ui/badge';
import { formatMessage, useLocale, useMessages } from '@/i18n';
import type { Locale } from '@/i18n';
import { securityMessages } from '@/i18n/security';
import { sharingMessages } from '@/i18n/sharing';
import { WriteOfflineError } from '@/lib/immediateWrite';

function formatDate(iso: string | null | undefined, locale: Locale, unknownDate: string): string {
  if (!iso) return unknownDate;
  const date = new Date(iso);
  return Number.isNaN(date.getTime()) ? unknownDate : date.toLocaleString(locale);
}

type PendingRevoke = { id: string };
type RevokeError = 'offline' | 'requestFailed' | null;

export function SessionsList({ accountId }: { accountId: string }) {
  const t = useMessages(securityMessages);
  const { connectionUnavailable } = useMessages(sharingMessages);
  const locale = useLocale();
  const { data: sessions, isLoading, isError, isPaused, refetch } = useSessions(accountId);
  const revoke = useRevokeSession();
  const revokeOthers = useRevokeOtherSessions();
  const [pending, setPending] = useState<PendingRevoke | null>(null);
  const [revokeError, setRevokeError] = useState<RevokeError>(null);
  const [confirmOthers, setConfirmOthers] = useState(false);
  const [othersError, setOthersError] = useState<RevokeError>(null);

  function errorMessage(error: RevokeError) {
    return error === 'offline' ? connectionUnavailable : error && t[error];
  }

  if (pending && (isPaused || isError || !sessions?.some(item => item.id === pending.id && !item.current))) {
    setPending(null);
  }
  if (confirmOthers && (isPaused || isError || !sessions?.some(item => !item.current))) {
    setConfirmOthers(false);
  }
  if (isPaused) return <AccountReadPaused onRetry={() => refetch({ cancelRefetch: false })} />;

  if (isLoading) {
    return (
      <div className="space-y-3">
        {[...Array(2)].map((_, i) => (
          <div key={i} className="h-14 rounded-lg bg-muted animate-pulse" />
        ))}
      </div>
    );
  }

  if (isError || !sessions) {
    return (
      <p className="text-sm text-destructive py-2" role="alert">
        {t.sessionsLoadError}
      </p>
    );
  }

  function handleRevokeClick(id: string) {
    setRevokeError(null);
    setPending({ id });
  }

  function handleConfirm() {
    if (!pending) return;
    revoke.mutate(pending.id, {
      onSuccess: () => {
        setPending(null);
      },
      onError: (err) => setRevokeError(err instanceof WriteOfflineError ? 'offline' : 'requestFailed'),
    });
  }

  function handleConfirmOthers() {
    revokeOthers.mutate(undefined, {
      onSuccess: () => setConfirmOthers(false),
      onError: (err) => setOthersError(err instanceof WriteOfflineError ? 'offline' : 'requestFailed'),
    });
  }

  const otherCount = sessions.filter((s) => !s.current).length;

  return (
    <>
      <ul className="divide-y divide-border rounded-lg border">
        {sessions.map((session) => (
          <li key={session.id} className="flex items-center justify-between gap-4 px-4 py-3">
            <div className="min-w-0 flex-1">
              <p className="truncate text-sm font-medium">
                {session.userAgent ?? t.unknownDevice}
              </p>
              <p className="text-xs text-muted-foreground mt-0.5">
                {formatMessage(t.lastUsed, { date: formatDate(session.lastUsedAt, locale, t.unknownDate) })}
                {session.createdFromIp ? ` · ${session.createdFromIp}` : ''}
              </p>
            </div>
            <div className="flex items-center gap-2 shrink-0">
              {session.current && (
                <Badge variant="secondary">{t.thisDevice}</Badge>
              )}
              {!session.current && (
                <button
                  type="button"
                  onClick={() => handleRevokeClick(session.id)}
                  className="text-xs text-destructive hover:underline focus:outline-none"
                  aria-label={session.userAgent == null
                    ? t.revokeUnknownAria
                    : formatMessage(t.revokeAria, { device: session.userAgent })}
                >
                  {t.revoke}
                </button>
              )}
            </div>
          </li>
        ))}
      </ul>

      {otherCount > 0 && (
        <div className="mt-3 flex justify-end">
          <button
            type="button"
            onClick={() => {
              setOthersError(null);
              setConfirmOthers(true);
            }}
            className="text-xs text-destructive hover:underline focus:outline-none"
          >
            {t.revokeOthers}
          </button>
        </div>
      )}

      {confirmOthers && (
        <ConfirmRevokeDialog
          open
          onOpenChange={(open) => {
            if (!open) {
              setConfirmOthers(false);
              setOthersError(null);
            }
          }}
          title={t.revokeOthersTitle}
          body={t.revokeOthersDescription}
          onConfirm={handleConfirmOthers}
          pending={revokeOthers.isPending}
          error={errorMessage(othersError)}
        />
      )}

      {pending && (
        <ConfirmRevokeDialog
          open
          onOpenChange={(open) => {
            if (!open) {
              setPending(null);
              setRevokeError(null);
            }
          }}
          title={t.revokeSessionTitle}
          body={t.revokeSessionDescription}
          onConfirm={handleConfirm}
          pending={revoke.isPending}
          error={errorMessage(revokeError)}
        />
      )}
    </>
  );
}

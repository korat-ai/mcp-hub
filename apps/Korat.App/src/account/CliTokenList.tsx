/**
 * CliTokenList — display issued CLI tokens and allow revoking them.
 *
 * Behaviour (spec §3.5, SC-9):
 *  - Reads tokens from useCliTokens (GET /api/cli/tokens).
 *  - Each token row shows name, createdAt, and lastUsedAt (or "Never").
 *  - Revoke flows through ConfirmRevokeDialog (no accidental one-click revoke).
 *  - Successful revoke invalidates cli.tokens so the list refreshes automatically.
 *  - A failed revoke surfaces an inline error inside the dialog; the dialog
 *    stays open so the user can retry or cancel.
 *  - Empty state rendered when the list is empty.
 */
import { AccountReadPaused } from '@/account/AccountReadPaused';
import { useState } from 'react';
import { useCliTokens, useRevokeCliToken } from '@/account/hooks';
import { ConfirmRevokeDialog } from '@/account/ConfirmRevokeDialog';
import { formatMessage, useLocale, useMessages } from '@/i18n';
import type { Locale } from '@/i18n';
import { cliMessages } from '@/i18n/cli';
import { sharingMessages } from '@/i18n/sharing';
import { WriteOfflineError } from '@/lib/immediateWrite';

type PendingRevoke = { id: string; name: string };

function formatDate(iso: string, locale: Locale, unknownDate: string): string {
  const date = new Date(iso);
  return Number.isNaN(date.getTime()) ? unknownDate : date.toLocaleString(locale);
}

export function CliTokenList({ accountId }: { accountId: string }) {
  const t = useMessages(cliMessages);
  const { connectionUnavailable } = useMessages(sharingMessages);
  const locale = useLocale();
  const { data: tokens, isLoading, isError, isPaused, refetch } = useCliTokens(accountId);
  const revoke = useRevokeCliToken();
  const [pending, setPending] = useState<PendingRevoke | null>(null);
  const [revokeError, setRevokeError] = useState<'offline' | 'requestFailed' | null>(null);

  if (pending && (isPaused || isError || !tokens?.some(item => item.id === pending.id))) {
    setPending(null);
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

  if (isError || !tokens) {
    return (
      <p className="text-sm text-destructive py-2" role="alert">
        {t.tokensLoadError}
      </p>
    );
  }

  if (tokens.length === 0) {
    return (
      <p className="text-sm text-muted-foreground py-4 text-center">
        {t.noTokens}
      </p>
    );
  }

  function handleRevokeClick(id: string, name: string) {
    setRevokeError(null);
    setPending({ id, name });
  }

  function handleConfirm() {
    if (!pending) return;
    const { id } = pending;
    revoke.mutate(id, {
      onSuccess: () => {
        setPending(null);
      },
      onError: (err) => setRevokeError(err instanceof WriteOfflineError ? 'offline' : 'requestFailed'),
    });
  }

  return (
    <>
      <ul className="divide-y divide-border rounded-lg border">
        {tokens.map((token) => (
          <li key={token.id} className="flex items-center justify-between gap-4 px-4 py-3">
            <div className="min-w-0 flex-1">
              <p className="truncate text-sm font-medium">{token.name}</p>
              <p className="text-xs text-muted-foreground mt-0.5">
                {formatMessage(t.created, { date: formatDate(token.createdAt, locale, t.unknownDate) })}
                {' · '}
                {formatMessage(t.lastUsed, {
                  date: token.lastUsedAt ? formatDate(token.lastUsedAt, locale, t.unknownDate) : t.neverUsed,
                })}
                {token.expiresAt && (
                  <> · {formatMessage(t.expires, { date: formatDate(token.expiresAt, locale, t.unknownDate) })}</>
                )}
              </p>
            </div>
            <div className="shrink-0">
              <button
                type="button"
                onClick={() => handleRevokeClick(token.id, token.name)}
                className="text-xs text-destructive hover:underline focus:outline-none"
                aria-label={formatMessage(t.revokeAria, { name: token.name })}
              >
                {t.revoke}
              </button>
            </div>
          </li>
        ))}
      </ul>

      {pending && (
        <ConfirmRevokeDialog
          open
          onOpenChange={(open) => {
            if (!open) {
              setPending(null);
              setRevokeError(null);
            }
          }}
          title={t.revokeTitle}
          body={formatMessage(t.revokeDescription, { name: pending.name })}
          onConfirm={handleConfirm}
          pending={revoke.isPending}
          error={revokeError === 'offline' ? connectionUnavailable : revokeError && t[revokeError]}
          confirmLabel={t.revokeToken}
        />
      )}
    </>
  );
}

/**
 * EmailChangeForm — submit a new email address for re-verification.
 *
 * Behaviour (spec §3.2, SC-5, SC-10):
 *  - Shows the user's current primary email for reference.
 *  - Submits to POST /api/auth/email/change via useRequestEmailChange.
 *  - On success (202): shows "check your inbox" pending state; does NOT mutate auth.me
 *    (the email is not promoted until the user clicks the verification link).
 *  - Anti-enumeration: the backend returns 202 even when the address is taken, so no
 *    409 "already in use" branch exists here. A verification link is sent only when
 *    the address is genuinely available; otherwise the request is silently absorbed.
 *  - 429 → "Too many requests — try again later."
 *  - Other API errors show safe fallback guidance.
 *  - Submit disabled while mutation is pending (no double-submit).
 */
import { useState } from 'react';
import type { MeDto } from '@/types/api';
import { useRequestEmailChange } from '@/account/hooks';
import { formatMessage, useLocale, useMessages } from '@/i18n';
import { securityMessages } from '@/i18n/security';
import { sharingMessages } from '@/i18n/sharing';
import { WriteOfflineError } from '@/lib/immediateWrite';
import { ApiError, apiErrorCode } from '@/lib/api';

interface Props {
  me: MeDto;
}

type EmailChangeError = 'missingEmail' | 'invalidEmail' | 'sameEmail' | 'rateLimited' | 'requestFailed' | 'offline';

type EmailChangeView = 'persisted' | 'editing' | { sentTo: string; previousExpiry?: string };

function mapError(err: unknown): EmailChangeError {
  if (err instanceof WriteOfflineError) return 'offline';
  if (err instanceof ApiError && err.status === 429) return 'rateLimited';
  const code = apiErrorCode(err, 400);
  if (code === 'same-as-current') return 'sameEmail';
  if (code === 'invalid-email') return 'invalidEmail';
  return 'requestFailed';
}

export function EmailChangeForm({ me }: Props) {
  const t = useMessages(securityMessages);
  const { connectionUnavailable } = useMessages(sharingMessages);
  const locale = useLocale();
  const [newEmail, setNewEmail] = useState('');
  const [view, setView] = useState<EmailChangeView>('persisted');
  const [localError, setLocalError] = useState<EmailChangeError | null>(null);

  const request = useRequestEmailChange();

  const serverPending = me.pendingEmailChange;
  const sent = typeof view === 'object' ? view : undefined;
  const pendingAddress = sent?.sentTo ?? (view === 'persisted' ? serverPending?.newEmail : undefined);
  // A 202 does not supply an expiry. Only show an updated expiry matching the newly requested address.
  const hasUpdatedExpiry = sent && serverPending
    && serverPending.newEmail.toLowerCase() === sent.sentTo.toLowerCase()
    && serverPending.expiresAt !== sent.previousExpiry;
  const pendingExpiresAt = view === 'persisted' || hasUpdatedExpiry ? serverPending?.expiresAt : undefined;

  function handleSubmit(e: React.FormEvent) {
    e.preventDefault();
    setLocalError(null);

    const trimmed = newEmail.trim();
    if (!trimmed) {
      setLocalError('missingEmail');
      return;
    }
    if (trimmed.toLowerCase() === me.primaryEmail.toLowerCase()) {
      setLocalError('sameEmail');
      return;
    }

    request.mutate(
      { newEmail: trimmed },
      {
        onSuccess: () => {
          setView({ sentTo: trimmed, previousExpiry: serverPending?.expiresAt });
          setNewEmail('');
        },
        onError: (err) => {
          setLocalError(mapError(err));
        },
      },
    );
  }

  const errorMessage = localError === 'offline' ? connectionUnavailable : localError && t[localError];

  return (
    <form onSubmit={handleSubmit} className="space-y-3">
      <p className="text-sm text-muted-foreground">
        {t.currentEmail} <span className="font-medium text-foreground">{me.primaryEmail}</span>
      </p>

      {pendingAddress !== undefined ? (
        <div className="rounded-md bg-muted px-4 py-3 text-sm">
          <p className="font-medium">{t.checkInbox}</p>
          <p className="text-muted-foreground mt-1">
            {formatMessage(t.sentTo, { email: pendingAddress })}
          </p>
          {pendingExpiresAt && (
            <p className="text-muted-foreground text-xs mt-1">
              {formatMessage(t.linkExpires, { time: new Date(pendingExpiresAt).toLocaleTimeString(locale) })}
            </p>
          )}
          <p className="text-xs text-amber-600 dark:text-amber-400 mt-1">
            {t.linkInvalidation}
          </p>
          <button
            type="button"
            onClick={() => setView('editing')}
            className="mt-2 text-xs underline underline-offset-2 hover:no-underline"
          >
            {t.sendDifferentAddress}
          </button>
        </div>
      ) : (
        <>
          <div className="space-y-1.5">
            <label htmlFor="new-email" className="block text-sm font-medium">
              {t.newEmail}
            </label>
            <input
              id="new-email"
              type="email"
              value={newEmail}
              onChange={(e) => {
                setNewEmail(e.target.value);
                setLocalError(null);
              }}
              placeholder="new@example.com"
              className="w-full rounded-md border border-input bg-background px-3 py-2 text-sm focus:outline-none focus:ring-2 focus:ring-ring"
              aria-describedby={errorMessage ? 'email-change-error' : undefined}
              disabled={request.isPending}
            />
            {errorMessage && (
              <p
                id="email-change-error"
                role="alert"
                className="text-xs text-destructive"
              >
                {errorMessage}
              </p>
            )}
          </div>
          <button
            type="submit"
            disabled={request.isPending}
            className="inline-flex items-center rounded-md bg-primary px-3 py-1.5 text-sm font-medium text-primary-foreground hover:bg-primary/90 disabled:opacity-50 transition-colors"
            aria-label={t.sendLink}
          >
            {request.isPending ? t.sending : t.sendLink}
          </button>
        </>
      )}
    </form>
  );
}

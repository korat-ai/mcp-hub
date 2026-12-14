/**
 * DisplayNameForm — let the user update their display name.
 *
 * Rules:
 *  - Display name must not be blank (client-side guard before calling the API).
 *  - Submit is disabled while the mutation is pending (no double-submit).
 *  - On success, inline confirmation is shown and auth.me is invalidated via
 *    useUpdateMe (spec §3.1).
 *  - On API error, the error message is surfaced inline.
 */
import { useState } from 'react';
import type { MeDto } from '@/types/api';
import { useUpdateMe } from '@/account/hooks';
import { useMessages } from '@/i18n';
import { profileMessages } from '@/i18n/profile';
import { sharingMessages } from '@/i18n/sharing';
import { WriteOfflineError } from '@/lib/immediateWrite';
import { apiErrorCode } from '@/lib/api';

interface Props {
  me: MeDto;
}

type DisplayNameError = 'blankName' | 'invalidName' | 'saveError' | 'offline';

export function DisplayNameForm({ me }: Props) {
  const t = useMessages(profileMessages);
  const { connectionUnavailable } = useMessages(sharingMessages);
  const [value, setValue] = useState(me.displayName ?? '');
  const [localError, setLocalError] = useState<DisplayNameError | null>(null);
  const [success, setSuccess] = useState(false);

  const update = useUpdateMe();

  function handleSubmit(e: React.FormEvent) {
    e.preventDefault();
    setLocalError(null);
    setSuccess(false);

    const trimmed = value.trim();
    if (!trimmed) {
      setLocalError('blankName');
      return;
    }

    update.mutate(
      { displayName: trimmed },
      {
        onSuccess: () => setSuccess(true),
        onError: (err) => {
          if (err instanceof WriteOfflineError) {
            setLocalError('offline');
          } else {
            setLocalError(apiErrorCode(err, 400) === 'display-name-invalid' ? 'invalidName' : 'saveError');
          }
        },
      },
    );
  }

  const errorMessage = localError === 'offline' ? connectionUnavailable : localError && t[localError];

  return (
    <form onSubmit={handleSubmit} className="space-y-3">
      <div className="space-y-1.5">
        <label htmlFor="display-name" className="block text-sm font-medium">
          {t.displayName}
        </label>
        <input
          id="display-name"
          type="text"
          value={value}
          onChange={(e) => {
            setValue(e.target.value);
            setLocalError(null);
            setSuccess(false);
          }}
          maxLength={100}
          className="w-full rounded-md border border-input bg-background px-3 py-2 text-sm focus:outline-none focus:ring-2 focus:ring-ring"
          aria-describedby={errorMessage ? 'display-name-error' : undefined}
        />
        {errorMessage && (
          <p
            id="display-name-error"
            role="alert"
            className="text-xs text-destructive"
          >
            {errorMessage}
          </p>
        )}
        {success && !errorMessage && (
          <p className="text-xs text-green-600 dark:text-green-400">
            {t.saved}
          </p>
        )}
      </div>
      <button
        type="submit"
        disabled={update.isPending}
        className="inline-flex items-center rounded-md bg-primary px-3 py-1.5 text-sm font-medium text-primary-foreground hover:bg-primary/90 disabled:opacity-50 transition-colors"
        aria-label={t.save}
      >
        {update.isPending ? t.saving : t.save}
      </button>
    </form>
  );
}

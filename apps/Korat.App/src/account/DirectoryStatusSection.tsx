import { AlertTriangle } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { Card, CardContent, CardHeader } from '@/components/ui/card';
import { useLocale, useMessages } from '@/i18n';
import { directoryStatusMessages } from '@/i18n/directoryStatus';
import type { DirectoryAttemptOutcome, DirectorySnapshotState, OrganizationDirectoryStatusDto, OrganizationSharingDto } from '@/types/api';

type Messages = typeof directoryStatusMessages.en;

const snapshotLabels = {
  current: 'current',
  stale: 'stale',
  unconfirmed: 'unconfirmed',
} as const satisfies Record<DirectorySnapshotState, keyof Messages>;

const attemptActions = {
  unavailable: 'checkApproval',
  notIncluded: 'checkApproval',
  notYetActive: 'checkApproval',
  expired: 'checkApproval',
  revoked: 'checkApproval',
  noChanges: 'checkObservation',
  completed: 'checkObservation',
  invalidExport: 'checkExport',
  sourceUnavailable: 'checkSource',
  writeUnconfirmed: 'reconcileWrite',
} as const satisfies Record<DirectoryAttemptOutcome, keyof Messages>;

function StatusLine({ label, warning }: { label: string; warning: boolean }) {
  return (
    <p className={`flex items-start gap-1.5 font-semibold ${warning ? 'text-amber-700 dark:text-amber-400' : ''}`}>
      {warning && <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />}
      <span className="min-w-0 break-words">{label}</span>
    </p>
  );
}

function DateField({ label, value, format, fallback }: {
  label: string;
  value: string;
  format: Intl.DateTimeFormat;
  fallback: string;
}) {
  const timestamp = Date.parse(value);
  return (
    <div>
      <dt className="text-xs text-muted-foreground">{label}</dt>
      <dd className="break-words">
        {Number.isFinite(timestamp) ? <time dateTime={value}>{format.format(timestamp)}</time> : fallback}
      </dd>
    </div>
  );
}

function SnapshotStatus({ directory, format, t }: {
  directory: OrganizationDirectoryStatusDto;
  format: Intl.DateTimeFormat;
  t: Messages;
}) {
  const { snapshot, lastAttempt } = directory;
  if (!snapshot) return <StatusLine label={t.noSnapshot} warning />;
  const state = Object.hasOwn(snapshotLabels, snapshot.state) ? snapshot.state : 'unconfirmed';

  return (
    <div className="space-y-2">
      <StatusLine label={t[snapshotLabels[state]]} warning={state !== 'current'} />
      <dl className="space-y-2">
        <DateField label={t.observedAt} value={snapshot.observedAt} format={format} fallback={t.unknownTime} />
        <DateField label={t.validUntil} value={snapshot.validUntil} format={format} fallback={t.unknownTime} />
      </dl>
      {state === 'stale' && lastAttempt?.outcome !== 'writeUnconfirmed' &&
        <p className="text-muted-foreground">{t.freshExport}</p>}
      {state === 'unconfirmed' && <p className="text-muted-foreground">{t.checkSourceTime}</p>}
    </div>
  );
}

function LastAttemptStatus({ directory, format, t }: {
  directory: OrganizationDirectoryStatusDto;
  format: Intl.DateTimeFormat;
  t: Messages;
}) {
  const attempt = directory.lastAttempt;
  if (!attempt) return <p>{t.noAttempt}</p>;
  const knownOutcome = Object.hasOwn(attemptActions, attempt.outcome);
  let action: keyof Messages = knownOutcome ? attemptActions[attempt.outcome] : 'checkOutcome';
  if (action === 'checkObservation' && !directory.snapshot) {
    // A just-completed write can be newer than this read. A first empty poll has no time to check.
    action = attempt.outcome === 'noChanges' ? 'freshExport' : 'checkOutcome';
  }

  return (
    <div className="space-y-2">
      <StatusLine label={knownOutcome ? t[attempt.outcome] : t.unknownOutcome}
        warning={attempt.outcome !== 'completed' && attempt.outcome !== 'noChanges'} />
      <dl>
        <DateField label={t.finishedAt} value={attempt.finishedAt} format={format} fallback={t.unknownTime} />
      </dl>
      <p className="text-muted-foreground">{t[action]}</p>
    </div>
  );
}

export function DirectoryStatusSection({ organizations, refresh, disabled }: {
  organizations: OrganizationSharingDto['organizations'];
  refresh: () => Promise<unknown>;
  disabled: boolean;
}) {
  const t = useMessages(directoryStatusMessages);
  const locale = useLocale();
  const reported = organizations.flatMap(({ id, name, directory }) => directory ? [{ id, name, directory }] : []);
  if (!reported.length) return null;

  const format = new Intl.DateTimeFormat(locale, { dateStyle: 'medium', timeStyle: 'medium', timeZone: 'UTC' });

  return (
    <section aria-labelledby="directory-status-heading" className="space-y-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h4 id="directory-status-heading" className="font-semibold">{t.title}</h4>
        <Button variant="outline" type="button" size="sm" className="min-h-10" disabled={disabled} onClick={() => void refresh()}>
          {t.refresh}
        </Button>
      </div>
      <div className="space-y-1 text-sm text-muted-foreground">
        <p>{t.description}</p>
        <p>{t.localHistory}</p>
      </div>
      <ul className="space-y-3">
        {reported.map(({ id, name, directory }) => (
          <li key={id} className="min-w-0">
            <Card>
              <CardHeader>
                <h5 className="break-words font-semibold">{name}</h5>
                <p className="text-xs text-muted-foreground">
                  {t.organizationId} <code className="break-all">{id}</code>
                </p>
                <dl className="mt-1">
                  <DateField label={t.checkedAt} value={directory.checkedAt} format={format} fallback={t.unknownTime} />
                </dl>
              </CardHeader>
              <CardContent className="grid min-w-0 gap-4 md:grid-cols-2">
                <div className="min-w-0 space-y-2 border-t border-border pt-3">
                  <h6 className="text-xs font-semibold text-muted-foreground">{t.snapshot}</h6>
                  <SnapshotStatus directory={directory} format={format} t={t} />
                </div>
                <div className="min-w-0 space-y-2 border-t border-border pt-3">
                  <h6 className="text-xs font-semibold text-muted-foreground">{t.lastAttempt}</h6>
                  <LastAttemptStatus directory={directory} format={format} t={t} />
                </div>
              </CardContent>
            </Card>
          </li>
        ))}
      </ul>
    </section>
  );
}

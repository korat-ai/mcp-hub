import { useMessages, formatMessage } from '@/i18n';
import { accessMessages } from '@/i18n/access';
import { useState } from 'react';
import { createFileRoute } from '@tanstack/react-router';
import { Plug } from 'lucide-react';
import {
  Table, TableBody, TableCell, TableHead, TableHeader, TableRow,
} from '@/components/ui/table';
import { Button } from '@/components/ui/button';
import { EmptyState } from '@/components/domain/EmptyState';
import { TableSkeleton } from '@/components/domain/TableSkeleton';
import { ErrorState } from '@/components/domain/ErrorState';
import { ConfirmDialog } from '@/components/domain/ConfirmDialog';
import { AccessSection } from '@/components/domain/AccessNav';
import { useOAuthConsents } from '@/hooks/useOAuthConsents';
import { useRevokeOAuthConsent } from '@/hooks/useRevokeOAuthConsent';
import { formatTimestamp } from '@/lib/time';
import { shortId } from '@/lib/format';
import type { OAuthConsentDto } from '@/types/api';

export const Route = createFileRoute('/connected-apps')({
  component: ConnectedAppsPage,
});

/** Exported for test harness — allows mounting in a minimal router. */
export { ConnectedAppsPage };

function ConnectedAppsPage() {
  const t = useMessages(accessMessages);
  const consents = useOAuthConsents();
  const revoke = useRevokeOAuthConsent();
  const [target, setTarget] = useState<OAuthConsentDto | null>(null);

  // A language change keeps the confirmation, a lost or changed target cancels it.
  if (target && (consents.isPaused || consents.isError ||
    !consents.data?.some(c => c.id === target.id && c.clientId === target.clientId && c.spaceId === target.spaceId))) {
    setTarget(null);
  }
  if (consents.isPaused) return <ErrorState message={t.offline} onRetry={() => void consents.refetch()} />;

  if (consents.isPending) {
    return (
      <AccessSection>
        <TableSkeleton headers={[t.client, t.space, t.connected, '']} />
      </AccessSection>
    );
  }

  if (consents.isError) {
    return (
      <AccessSection>
        <ErrorState
          message={t.loadApps}
          onRetry={() => consents.refetch()}
        />
      </AccessSection>
    );
  }

  if (consents.data.length === 0) {
    return (
      <AccessSection>
        <EmptyState
          icon={Plug}
          title={t.noApps}
          hint={t.noAppsHint}
        />
      </AccessSection>
    );
  }

  const targetLabel = target?.clientDisplayName ?? target?.clientId ?? '';

  return (
    <AccessSection>
      <Table className="access-records" role="table" aria-label={t.apps}>
        <TableHeader role="rowgroup">
          <TableRow role="row">
            <TableHead role="columnheader" className="eyebrow">{t.client}</TableHead>
            <TableHead role="columnheader" className="eyebrow">{t.space}</TableHead>
            <TableHead role="columnheader" className="eyebrow text-right">{t.connected}</TableHead>
            <TableHead role="columnheader" className="eyebrow text-right"><span className="sr-only">{t.revoke}</span></TableHead>
          </TableRow>
        </TableHeader>
        <TableBody role="rowgroup">
          {consents.data.map((c) => (
            <TableRow role="row" key={c.id}>
              <TableCell role="cell" data-label={t.client}>{c.clientDisplayName ?? c.clientId ?? shortId(c.id)}</TableCell>
              <TableCell role="cell" data-label={t.space}>{c.spaceName || shortId(c.spaceId)}</TableCell>
              <TableCell role="cell" data-label={t.connected}
                className="text-right font-mono text-muted-foreground"
                title={formatTimestamp(c.createdAt)}
              >
                {formatTimestamp(c.createdAt)}
              </TableCell>
              <TableCell role="cell" className="text-right">
                <Button
                  variant="destructive"
                  size="sm"
                  disabled={revoke.isPending && revoke.variables?.consentId === c.id}
                  onClick={() => setTarget(c)}
                >
                  {revoke.isPending && revoke.variables?.consentId === c.id ? '…' : t.revoke}
                </Button>
              </TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>

      <ConfirmDialog
        open={target !== null}
        onOpenChange={(open) => { if (!open) setTarget(null); }}
        title={t.revokeApp}
        description={formatMessage(t.revokeAppHint, { name: targetLabel })}
        confirmLabel={t.revokeAccess}
        destructive
        isPending={revoke.isPending}
        onConfirm={() => {
          if (!target) return;
          revoke.mutate(
            { consentId: target.id, clientName: targetLabel || target.id },
            { onSuccess: () => setTarget(null) },
          );
        }}
      />
    </AccessSection>
  );
}

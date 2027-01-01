import { AccountReadPaused } from '@/account/AccountReadPaused';
import { useEffect, useId, useRef, useState } from 'react';
import { Link } from '@tanstack/react-router';
import { ArrowRight, Copy, Users } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { Card, CardContent, CardHeader } from '@/components/ui/card';
import { ConfirmDialog } from '@/components/domain/ConfirmDialog';
import { useNow } from '@/hooks/useNow';
import { formatMessage, useMessages } from '@/i18n';
import { sharingMessages } from '@/i18n/sharing';
import type { SharingMessageKey } from '@/i18n/sharing';
import { api, ApiError } from '@/lib/api';
import { cn } from '@/lib/utils';
import type { OrganizationSharingDto, SharingOperationIdentity } from '@/types/api';
import { invitationIsExpired, removalScopeForSpace, removalScopeKey, useOrganizationSharingPage } from './organizationSharing';
import type { ConfirmedRemoval } from './organizationSharing';
import { InvitationDetails, SharingSpaceCard, SpaceIdLabel } from './SharingSpaceCard';
import type { SharingAction } from './SharingSpaceCard';
import { SharingSignIn } from './SharingSignIn';
import { DirectoryStatusSection } from './DirectoryStatusSection';
import { EmployeeAccessSection } from './EmployeeAccessSection';

const CONFIRMATION_LABELS = {
  decline: 'declineInvitation',
  revoke: 'revokeAssignment',
  withdraw: 'withdrawInvitation',
  disable: 'disableSharing',
} as const;

export function OrganizationSharingSection() {
  const t = useMessages(sharingMessages);
  const { data, error, fetchStatus, refresh } = useOrganizationSharingPage();
  const loading = fetchStatus === 'fetching' || (!data && !error);
  const showingData = fetchStatus === 'idle' && !error && Boolean(data);

  return (
    <section className="max-w-4xl space-y-6" aria-labelledby="team-sharing-heading">
      <header className="space-y-1">
        <h3 id="team-sharing-heading" className="flex items-center gap-2 text-lg font-semibold">
          <Users aria-hidden="true" className="size-5 text-primary" />
          {t.title}
        </h3>
        <p className="text-sm text-muted-foreground">
          {t.intro}
        </p>
      </header>
      {showingData && (
        <Card size="sm">
          <CardContent className="flex flex-wrap items-center justify-between gap-3">
            <p className="text-muted-foreground">{t.servicesIntro}</p>
            <Button asChild variant="outline" className="min-h-10">
              <Link to="/account/services">{t.services} <ArrowRight aria-hidden="true" /></Link>
            </Button>
          </CardContent>
        </Card>
      )}
      {fetchStatus === 'paused' ? <AccountReadPaused onRetry={refresh} />
        : loading ? <p role="status" className="text-sm text-muted-foreground">{t.loading}</p>
          : error && <SharingLoadError error={error} refresh={refresh} />}
      {data && (
        <OrganizationSharingContent key={data.accountId} overview={data} visible={showingData}
          refresh={() => refresh({ cancelRefetch: true })} />
      )}
    </section>
  );
}

export function OrganizationSharingContent({ overview, visible, refresh }: {
  overview: OrganizationSharingDto;
  visible: boolean;
  refresh: () => Promise<unknown>;
}) {
  const [signInStatus, setSignInStatus] = useState<401 | 403>();
  if (signInStatus) return visible ? <SharingSignIn workAccount={signInStatus === 403} /> : null;
  return (
    <>
      <EmployeeAccessSection overview={overview} visible={visible} refresh={refresh} onSignInRequired={setSignInStatus} />
      <SharingOverview overview={overview} visible={visible} refresh={refresh} onSignInRequired={setSignInStatus} />
    </>
  );
}

function statusOf(error: unknown) {
  return error instanceof ApiError ? error.status : undefined;
}

function SharingLoadError({ error, refresh }: { error: Error; refresh: () => Promise<unknown> }) {
  const t = useMessages(sharingMessages);
  const status = statusOf(error);
  if (status === 401 || status === 403) return <SharingSignIn workAccount={status === 403} />;
  if (status === 404) {
    return <p role="status" className="text-sm text-muted-foreground">{t.unavailable}</p>;
  }
  return (
    <div className="space-y-2">
      <p role="alert" className="text-sm text-destructive">{t.loadFailed}</p>
      <Button variant="outline" onClick={() => void refresh()}>{t.reloadSharing}</Button>
    </div>
  );
}

function AccountIdCard({ accountId }: { accountId: string }) {
  const t = useMessages(sharingMessages);
  const [copyMessage, setCopyMessage] = useState<'accountIdCopied' | 'copyAccountIdManually'>();

  async function copyAccountId() {
    try {
      await navigator.clipboard.writeText(accountId);
      setCopyMessage('accountIdCopied');
    } catch {
      setCopyMessage('copyAccountIdManually');
    }
  }

  return (
    <Card>
      <CardHeader>
        <h4 className="font-semibold">{t.yourAccountId}</h4>
        <p className="text-muted-foreground">{t.shareAccountId}</p>
      </CardHeader>
      <CardContent>
        <div className="flex flex-wrap items-center gap-2">
          <code className="min-w-0 select-all break-all rounded-md bg-muted px-3 py-2 font-mono text-xs">
            {accountId}
          </code>
          <Button variant="outline" size="sm" onClick={() => void copyAccountId()}>
            <Copy aria-hidden="true" /> {t.copyAccountId}
          </Button>
        </div>
        <p role="status" className="mt-1 text-xs text-muted-foreground">{copyMessage && t[copyMessage]}</p>
      </CardContent>
    </Card>
  );
}

type Operation = { action: SharingAction; identity: SharingOperationIdentity };
type PendingConfirmation = { action: SharingAction; overview: OrganizationSharingDto };

function focusFeedback(element: HTMLDivElement | null) {
  // The fixed mobile navigation can cover a message at the viewport edge.
  element?.focus({ preventScroll: true });
  element?.scrollIntoView?.({ block: 'center' });
}

function SharingOverview({ overview, refresh, visible, onSignInRequired }: {
  overview: OrganizationSharingDto;
  refresh: () => Promise<unknown>;
  visible: boolean;
  onSignInRequired: (status: 401 | 403) => void;
}) {
  const t = useMessages(sharingMessages);
  const { accountId, organizations, ownedSpaces, sent, received } = overview;
  const now = useNow(1_000);
  const incomingId = useId();
  const retryTargetId = useId();
  const running = useRef(false);
  const confirmationTrigger = useRef<HTMLElement | null>(null);
  const feedback = useRef<HTMLDivElement>(null);
  const focusResult = useRef(false);
  const [busy, setBusy] = useState(false);
  const [pendingConfirmation, setPendingConfirmation] = useState<PendingConfirmation>();
  const [retryOperation, setRetryOperation] = useState<Operation>();
  const [failure, setFailure] = useState<SharingMessageKey>();
  const [success, setSuccess] = useState<SharingMessageKey>();
  const [openHistory, setOpenHistory] = useState<string | null>(null);
  const [historyRevision, setHistoryRevision] = useState(0);
  const [confirmedRemoval, setConfirmedRemoval] = useState<ConfirmedRemoval>();
  const [resultRequest, setResultRequest] = useState<number>();
  const resultRequests = useRef(0);
  // A temporary overview reload unmounts the history. Remember the receipt,
  // but never replay the user's earlier focus request when the list returns.
  if (!visible && resultRequest !== undefined) setResultRequest(undefined);
  const removalInScope = confirmedRemoval && ownedSpaces.some((space) => {
    const scope = removalScopeForSpace(accountId, organizations, space);
    return scope && JSON.stringify(removalScopeKey(scope)) === confirmedRemoval.scopeKey;
  });

  if (visible && confirmedRemoval && !removalInScope) {
    setOpenHistory(null);
    setConfirmedRemoval(undefined);
    setResultRequest(undefined);
  }

  // A slow refresh unmounts the busy message that received focus as the dialog closed.
  useEffect(() => {
    if (!focusResult.current || busy || !visible) return;
    focusResult.current = false;
    if (document.activeElement === document.body || document.activeElement === feedback.current) {
      focusFeedback(feedback.current);
    }
  }, [busy, visible, failure, success]);

  // A fast refresh can replace the list without a visible loading state.
  const confirmation = pendingConfirmation?.action.confirmation;
  if (pendingConfirmation && (!visible || pendingConfirmation.overview !== overview
    || (confirmation?.kind === 'decline' && invitationIsExpired(confirmation.invitation, now)))) {
    setPendingConfirmation(undefined);
    if (visible) setFailure('itemChanged');
  }

  async function execute(operation: Operation) {
    if (running.current) return;
    running.current = true;
    focusResult.current = Boolean(operation.action.confirmation);
    setBusy(true);
    setPendingConfirmation(undefined);
    setRetryOperation(undefined);
    setSuccess(undefined);
    setFailure(undefined);
    setConfirmedRemoval(undefined);
    setResultRequest(undefined);

    try {
      await operation.action.run(operation.identity);
      operation.action.onSuccess?.();
      setSuccess(operation.action.success);
      await refresh();
      const removal = operation.action.removal;
      if (removal) {
        setOpenHistory(removal.scopeKey);
        setHistoryRevision((revision) => revision + 1);
        setConfirmedRemoval(removal);
      }
    } catch (error) {
      const status = statusOf(error);
      if (status === 401 || status === 403) {
        onSignInRequired(status);
      } else if (status === 404 || status === 409) {
        setFailure('itemChanged');
        await refresh();
      } else if (status === 400) {
        setFailure('invalidDetails');
      } else {
        setFailure('ambiguousResult');
        setRetryOperation(operation);
      }
    } finally {
      running.current = false;
      setBusy(false);
    }
  }

  function run(action: SharingAction) {
    void execute({ action, identity: { accountId, operationId: crypto.randomUUID() } });
  }

  function requestAction(action: SharingAction, trigger?: HTMLElement) {
    if (action.confirmation) {
      confirmationTrigger.current = trigger ?? (document.activeElement as HTMLElement | null);
      setPendingConfirmation({ action, overview });
    } else {
      run(action);
    }
  }

  async function discardRetry() {
    setBusy(true);
    await refresh();
    setRetryOperation(undefined);
    setFailure(undefined);
    setBusy(false);
  }

  if (!visible) return null;

  const actionsDisabled = busy || Boolean(retryOperation);
  // A colleague can rejoin the same Space before a lost reply is reconciled.
  // Only offer a retry while the original invitation or assignment is still shown.
  const retry = retryOperation?.action.confirmation;
  const retryTarget = retry && 'recipient' in retry ? retry : undefined;
  if (retryTarget && !busy && !sent.some(invite =>
    invite.id === retryTarget.invitationId && invite.spaceId === retryTarget.spaceId
    && invite.recipientId === retryTarget.recipient.accountId
    && (invite.status === 'accepted') === (retryTarget.kind === 'revoke')
  )) {
    setRetryOperation(undefined);
    setFailure('itemChanged');
  }

  const recipient = confirmation && 'recipient' in confirmation ? confirmation.recipient : undefined;
  const confirmationDescription = confirmation && (
    <>
      {t[`${confirmation.kind}Description`]}{' '}
      <span className="mt-3 block space-y-1 rounded-md border border-border px-3 py-2 text-left">
        {recipient?.profileName && (
          <span className="block font-medium text-foreground">
            <span className="sr-only">{t.recipientProfileName}:</span>{' '}<bdi>{recipient.profileName}</bdi>
          </span>
        )}{' '}
        {recipient && (
          <span className="block text-xs">{t.recipientAccountId}: <code dir="ltr">{recipient.accountId}</code></span>
        )}{' '}
        <span className="block text-xs"><SpaceIdLabel spaceId={confirmation.spaceId} /></span>
      </span>
    </>
  );

  return (
    <>
      <AccountIdCard accountId={accountId} />
      {(failure || success || busy) && (
        <div ref={feedback} tabIndex={-1} className={cn(
          'space-y-2 rounded-md border border-border bg-card px-4 py-3 text-sm wrap-anywhere',
          !retryTarget && 'sticky top-2 z-10',
        )}>
          {failure ? <p role="alert" className="text-destructive">{t[failure]}</p> : (
            <p role="status">{busy ? t.updating : success && t[success]}</p>
          )}
          {!busy && success && removalInScope && (
            <Button variant="outline" size="sm" className="min-h-9" onClick={() => {
              setOpenHistory(confirmedRemoval.scopeKey);
              setResultRequest(++resultRequests.current);
            }}>{t.showRemovalResult}</Button>
          )}
          {retryTarget && (
            <div id={retryTargetId} className="space-y-1 text-xs wrap-anywhere">
              <p className="font-medium">{t[CONFIRMATION_LABELS[retryTarget.kind]]}</p>
              <p>{t.recipientAccountId}: <code dir="ltr">{retryTarget.recipient.accountId}</code></p>
              <p><SpaceIdLabel spaceId={retryTarget.spaceId} /></p>
            </div>
          )}
          {retryOperation && (
            <div className="flex flex-wrap gap-2">
              <Button size="sm" className="h-auto min-h-9 max-w-full whitespace-normal"
                aria-describedby={retryTarget ? retryTargetId : undefined}
                onClick={() => void execute(retryOperation)} disabled={busy}>
                {t.retry}
              </Button>
              <Button variant="outline" size="sm" className="h-auto min-h-9 max-w-full whitespace-normal"
                onClick={() => void discardRetry()} disabled={busy}>
                {t.reloadDetails}
              </Button>
            </div>
          )}
        </div>
      )}
      <section aria-labelledby="sharing-incoming" className="space-y-3">
        <h4 id="sharing-incoming" className="font-semibold">{t.invitationsToYou}</h4>
        {received.length === 0 ? (
          <p className="text-sm text-muted-foreground">{t.noIncomingInvitations}</p>
        ) : (
          <Card>
            <CardContent>
              <ul className="divide-y divide-border">
                {received.map((invite) => {
                  const invitationId = `${incomingId}-${invite.id}`;
                  const detailsId = `${invitationId}-space`;
                  const acceptId = `${invitationId}-accept`;
                  const declineId = `${invitationId}-decline`;
                  return (
                    <li key={invite.id} className="flex flex-wrap items-center justify-between gap-3 py-3 first:pt-0 last:pb-0">
                      <InvitationDetails invitation={invite} now={now} detailsId={detailsId} />
                      {invite.status === 'pending' && !invitationIsExpired(invite, now) && (
                        <div className="flex flex-wrap gap-2">
                          <Button size="sm" disabled={actionsDisabled} aria-labelledby={`${acceptId} ${detailsId}`}
                            onClick={() => {
                              if (invitationIsExpired(invite, Date.now())) return;
                              requestAction({
                                run: (identity) => api.organizationSharing.respond(invite.id, 'accept', identity),
                                success: 'invitationAccepted',
                              });
                            }}>
                            <span id={acceptId}>{t.acceptInvitation}</span>
                          </Button>
                          <Button size="sm" variant="outline" disabled={actionsDisabled} aria-labelledby={`${declineId} ${detailsId}`}
                            onClick={(event) => requestAction({
                              run: (identity) => api.organizationSharing.respond(invite.id, 'decline', identity),
                              success: 'invitationDeclined',
                              confirmation: { kind: 'decline', name: invite.spaceName, spaceId: invite.spaceId, invitation: invite },
                            }, event.currentTarget)}>
                            <span id={declineId}>{t.decline}</span>
                          </Button>
                        </div>
                      )}
                    </li>
                  );
                })}
              </ul>
            </CardContent>
          </Card>
        )}
      </section>
      <section aria-labelledby="sharing-owned" className="space-y-3">
        <h4 id="sharing-owned" className="font-semibold">{t.ownedSpaces}</h4>
        {ownedSpaces.length === 0 ? (
          <p className="text-sm text-muted-foreground">{t.noOwnedSpaces}</p>
        ) : ownedSpaces.map((space) => (
          <SharingSpaceCard
            key={`${space.spaceId}:${space.bindingId ?? ''}`}
            space={space}
            accountId={accountId}
            organizations={organizations}
            invitations={sent.filter(({ spaceId }) => spaceId === space.spaceId)}
            now={now}
            disabled={actionsDisabled}
            onAction={requestAction}
            openHistory={openHistory}
            historyRevision={historyRevision}
            confirmedRemoval={removalInScope ? confirmedRemoval : undefined}
            resultRequest={resultRequest}
            onHistoryChange={(key) => {
              setOpenHistory(key);
              setResultRequest(undefined);
              setHistoryRevision((revision) => revision + 1);
            }}
          />
        ))}
      </section>
      <DirectoryStatusSection organizations={organizations} refresh={refresh} disabled={actionsDisabled} />
      {pendingConfirmation && confirmation && (
        <ConfirmDialog
          open
          onOpenChange={(open) => { if (!open) setPendingConfirmation(undefined); }}
          title={formatMessage(t[`${confirmation.kind}Title`], { name: confirmation.name })}
          description={confirmationDescription}
          confirmLabel={t[CONFIRMATION_LABELS[confirmation.kind]]}
          destructive
          onConfirm={() => {
            confirmationTrigger.current = null;
            // A click can arrive between the expiry instant and the next clock tick.
            if (confirmation.kind === 'decline' && invitationIsExpired(confirmation.invitation, Date.now())) {
              setPendingConfirmation(undefined);
              setFailure('itemChanged');
              return;
            }
            run(pendingConfirmation.action);
          }}
          onCloseAutoFocus={(event) => {
            event.preventDefault();
            const trigger = confirmationTrigger.current;
            if (trigger?.isConnected) trigger.focus({ preventScroll: true });
            else focusFeedback(feedback.current);
          }}
        />
      )}
    </>
  );
}

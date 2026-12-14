import { useRef, useState } from 'react';
import { Link } from '@tanstack/react-router';
import { ArrowRight, Copy, Users } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { Card, CardContent, CardHeader } from '@/components/ui/card';
import { ConfirmDialog } from '@/components/domain/ConfirmDialog';
import { useNow } from '@/hooks/useNow';
import { api, ApiError } from '@/lib/api';
import type { OrganizationSharingDto, SharingOperationIdentity } from '@/types/api';
import { invitationIsExpired, useOrganizationSharingPage } from './organizationSharing';
import { InvitationDetails, SharingSpaceCard } from './SharingSpaceCard';
import type { SharingAction } from './SharingSpaceCard';

const RETURN_URL = encodeURIComponent('/app/account/sharing');

export function OrganizationSharingSection() {
  const { data, error, refresh } = useOrganizationSharingPage();

  return (
    <section className="max-w-4xl space-y-6" aria-labelledby="team-sharing-heading">
      <header className="space-y-1">
        <h3 id="team-sharing-heading" className="flex items-center gap-2 text-lg font-semibold">
          <Users aria-hidden="true" className="size-5 text-primary" />
          Team sharing
        </h3>
        <p className="text-sm text-muted-foreground">
          Invite a colleague to join one of your Spaces. MCP tools require separate access.
        </p>
      </header>
      {data && (
        <Card size="sm">
          <CardContent className="flex flex-wrap items-center justify-between gap-3">
            <p className="text-muted-foreground">Review services and see what has been shared with you.</p>
            <Button asChild variant="outline" className="min-h-10">
              <Link to="/account/services">Services <ArrowRight aria-hidden="true" /></Link>
            </Button>
          </CardContent>
        </Card>
      )}
      {error ? <SharingLoadError error={error} refresh={refresh} /> : data ? (
        <SharingOverview key={data.accountId} overview={data} refresh={refresh} />
      ) : <p role="status" className="text-sm text-muted-foreground">Loading team sharing…</p>}
    </section>
  );
}

function statusOf(error: unknown) {
  return error instanceof ApiError ? error.status : undefined;
}

function SharingSignIn({ status }: { status: 401 | 403 }) {
  return (
    <Card>
      <CardContent className="space-y-3">
        <p role="status">
          {status === 403
            ? 'Sign in again with your organization SSO to manage team sharing.'
            : 'Sign in to view your team sharing details.'}
        </p>
        <Button asChild>
          {status === 403 ? (
            <a href={`/signin/korat?returnUrl=${RETURN_URL}`}>Continue with SSO</a>
          ) : <a href={`/app/signin?returnUrl=${RETURN_URL}`}>Sign in</a>}
        </Button>
      </CardContent>
    </Card>
  );
}

function SharingLoadError({ error, refresh }: { error: Error; refresh: () => Promise<unknown> }) {
  const status = statusOf(error);
  if (status === 401 || status === 403) return <SharingSignIn status={status} />;
  if (status === 404) {
    return <p role="status" className="text-sm text-muted-foreground">Team sharing is unavailable here.</p>;
  }
  return (
    <div className="space-y-2">
      <p role="alert" className="text-sm text-destructive">Could not load team sharing.</p>
      <Button variant="outline" onClick={() => void refresh()}>Reload team sharing</Button>
    </div>
  );
}

function AccountIdCard({ accountId }: { accountId: string }) {
  const [copyMessage, setCopyMessage] = useState('');

  async function copyAccountId() {
    try {
      await navigator.clipboard.writeText(accountId);
      setCopyMessage('Account ID copied.');
    } catch {
      setCopyMessage('Select the account ID to copy it manually.');
    }
  }

  return (
    <Card>
      <CardHeader>
        <h4 className="font-semibold">Your account ID</h4>
        <p className="text-muted-foreground">Share this ID with the Space owner so they can invite you.</p>
      </CardHeader>
      <CardContent>
        <div className="flex flex-wrap items-center gap-2">
          <code className="min-w-0 select-all break-all rounded-md bg-muted px-3 py-2 font-mono text-xs">
            {accountId}
          </code>
          <Button variant="outline" size="sm" onClick={() => void copyAccountId()}>
            <Copy aria-hidden="true" /> Copy account ID
          </Button>
        </div>
        <p role="status" className="mt-1 text-xs text-muted-foreground">{copyMessage}</p>
      </CardContent>
    </Card>
  );
}

type Operation = { action: SharingAction; identity: SharingOperationIdentity };

function SharingOverview({ overview, refresh }: {
  overview: OrganizationSharingDto;
  refresh: () => Promise<unknown>;
}) {
  const { accountId, organizations, ownedSpaces, sent, received } = overview;
  const now = useNow(1_000);
  const running = useRef(false);
  const confirmationTrigger = useRef<HTMLElement | null>(null);
  const feedback = useRef<HTMLDivElement>(null);
  const [busy, setBusy] = useState(false);
  const [pendingConfirmation, setPendingConfirmation] = useState<SharingAction>();
  const [retryOperation, setRetryOperation] = useState<Operation>();
  const [signInStatus, setSignInStatus] = useState<401 | 403>();
  const [failure, setFailure] = useState('');
  const [success, setSuccess] = useState('');

  async function execute(operation: Operation) {
    if (running.current) return;
    running.current = true;
    setBusy(true);
    setPendingConfirmation(undefined);
    setRetryOperation(undefined);
    setSuccess('');
    setFailure('');

    try {
      await operation.action.run(operation.identity);
      operation.action.onSuccess?.();
      setSuccess(operation.action.success);
      await refresh();
    } catch (error) {
      const status = statusOf(error);
      if (status === 401 || status === 403) {
        setSignInStatus(status);
      } else if (status === 404 || status === 409) {
        setFailure('This item has changed or is unavailable. Review the latest details and try again.');
        await refresh();
      } else if (status === 400) {
        setFailure('Check the details you entered. Your request could not be completed.');
      } else {
        setFailure('Could not confirm the result. Retry this action or reload the latest details.');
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

  function requestAction(action: SharingAction) {
    if (action.confirmation) {
      confirmationTrigger.current = document.activeElement as HTMLElement | null;
      setPendingConfirmation(action);
    } else {
      run(action);
    }
  }

  async function discardRetry() {
    setBusy(true);
    await refresh();
    setRetryOperation(undefined);
    setFailure('');
    setBusy(false);
  }

  if (signInStatus) return <SharingSignIn status={signInStatus} />;

  const actionsDisabled = busy || Boolean(retryOperation);
  const confirmation = pendingConfirmation?.confirmation;

  return (
    <>
      <AccountIdCard accountId={accountId} />
      {(failure || success || busy) && (
        <div ref={feedback} tabIndex={-1} className="sticky top-2 z-10 space-y-2 rounded-md border border-border bg-card px-4 py-3 text-sm">
          {failure ? <p role="alert" className="text-destructive">{failure}</p> : (
            <p role="status">{busy ? 'Updating team sharing…' : success}</p>
          )}
          {retryOperation && (
            <div className="flex flex-wrap gap-2">
              <Button size="sm" onClick={() => void execute(retryOperation)} disabled={busy}>
                Retry action
              </Button>
              <Button variant="outline" size="sm" onClick={() => void discardRetry()} disabled={busy}>
                Reload details
              </Button>
            </div>
          )}
        </div>
      )}
      <section aria-labelledby="sharing-incoming" className="space-y-3">
        <h4 id="sharing-incoming" className="font-semibold">Invitations to you</h4>
        {received.length === 0 ? (
          <p className="text-sm text-muted-foreground">You have no invitations or shared Space assignments.</p>
        ) : (
          <Card>
            <CardContent>
              <ul className="divide-y divide-border">
                {received.map((invite) => (
                  <li key={invite.id} className="flex flex-wrap items-center justify-between gap-3 py-3 first:pt-0 last:pb-0">
                    <InvitationDetails invitation={invite} now={now} />
                    {invite.status === 'pending' && !invitationIsExpired(invite, now) && (
                      <div className="flex flex-wrap gap-2">
                        <Button size="sm" disabled={actionsDisabled} onClick={() => {
                          if (invitationIsExpired(invite, Date.now())) return;
                          requestAction({
                            run: (identity) => api.organizationSharing.respond(invite.id, 'accept', identity),
                            success: 'Invitation accepted.',
                          });
                        }}>Accept invitation</Button>
                        <Button size="sm" variant="outline" disabled={actionsDisabled} onClick={() => requestAction({
                          run: (identity) => api.organizationSharing.respond(invite.id, 'decline', identity),
                          success: 'Invitation declined.',
                          confirmation: {
                            title: `Decline the invitation to ${invite.spaceName}?`,
                            description: 'The Space owner can send you a new invitation later.',
                            label: 'Decline invitation',
                          },
                        })}>Decline</Button>
                      </div>
                    )}
                  </li>
                ))}
              </ul>
            </CardContent>
          </Card>
        )}
      </section>
      <section aria-labelledby="sharing-owned" className="space-y-3">
        <h4 id="sharing-owned" className="font-semibold">Spaces you own</h4>
        {ownedSpaces.length === 0 ? (
          <p className="text-sm text-muted-foreground">You don’t own any Spaces.</p>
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
          />
        ))}
      </section>
      {pendingConfirmation && confirmation && (
        <ConfirmDialog
          open
          onOpenChange={(open) => { if (!open) setPendingConfirmation(undefined); }}
          title={confirmation.title}
          description={confirmation.description}
          confirmLabel={confirmation.label}
          destructive
          onConfirm={() => {
            confirmationTrigger.current = null;
            run(pendingConfirmation);
          }}
          onCloseAutoFocus={(event) => {
            event.preventDefault();
            (confirmationTrigger.current ?? feedback.current)?.focus({ preventScroll: true });
          }}
        />
      )}
    </>
  );
}

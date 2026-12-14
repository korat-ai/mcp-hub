import { useRef, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { ArrowLeft, LibraryBig, RefreshCw, ShieldCheck } from 'lucide-react';
import { ConfirmDialog } from '@/components/domain/ConfirmDialog';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Card, CardContent } from '@/components/ui/card';
import { api, ApiError } from '@/lib/api';
import type { SharingOperationIdentity } from '@/types/api';
import { useMe } from './hooks';
import { normalizeAccountId, serviceModeLabel } from './organizationSharing';
import { AssignServiceRoles, ServiceVersionDetails, SharedServiceWorkCard } from './SharedServiceWorkflow';
import type { ServiceCommand, ServiceConfirmation } from './SharedServiceWorkflow';

const RETURN_URL = encodeURIComponent('/app/account/services');

const statusMessages = {
  assign: 'Service roles assigned.',
  submit: 'Service submitted for review.',
  approve: 'Service approved for the recipient’s catalog.',
  reject: 'Service rejected.',
  withdraw: 'Service withdrawn.',
};

type ServiceOperation = { command: ServiceCommand; identity: SharingOperationIdentity };
type Feedback = { kind: 'error' | 'status'; text: string };

export function SharedServicesSection() {
  const me = useMe();
  const accountId = me.isSuccess && me.data ? normalizeAccountId(me.data.userId) : undefined;

  return (
    <section className="min-w-0 max-w-4xl space-y-6" aria-labelledby="shared-services-heading">
      <header className="space-y-2">
        <Link to="/account/sharing" className="inline-flex min-h-8 items-center gap-2 rounded text-sm text-primary underline-offset-4 hover:underline focus-visible:outline-2 focus-visible:outline-ring">
          <ArrowLeft aria-hidden="true" className="size-4" /> Back to Team sharing
        </Link>
        <h3 id="shared-services-heading" className="flex items-center gap-2 text-xl font-semibold tracking-tight">
          <LibraryBig aria-hidden="true" className="size-5 text-primary" /> Services
        </h3>
        <p className="text-sm text-muted-foreground">Review services for a teammate and browse services shared with you.</p>
      </header>
      {accountId ? <ServicesForAccount key={accountId} accountId={accountId} checkingAccount={me.isFetching} /> : (
        me.isPending ? <p role="status" className="text-sm text-muted-foreground">Checking your account…</p> : (
          <div className="space-y-3">
            <ServiceLoadError error={me.error} />
            {!(me.error instanceof ApiError && [401, 403].includes(me.error.status)) && (
              <Button type="button" variant="outline" className="min-h-10" disabled={me.isFetching} onClick={() => void me.refetch()}>
                <RefreshCw aria-hidden="true" /> Refresh services
              </Button>
            )}
          </div>
        )
      )}
    </section>
  );
}

function ServiceLoadError({ error }: { error: unknown }) {
  const status = error instanceof ApiError ? error.status : undefined;
  if (status === 401 || status === 403) {
    return (
      <Card>
        <CardContent className="space-y-3">
          <p role="alert">Sign in again with your organization SSO to view Services.</p>
          <Button asChild className="min-h-10">
            <a href={`/signin/korat?returnUrl=${RETURN_URL}`}>Continue with SSO</a>
          </Button>
        </CardContent>
      </Card>
    );
  }
  return (
    <p role="alert" className="text-sm text-destructive">
      {status === 404 ? 'The service catalog is unavailable here.' : 'Could not load Services. Refresh and try again.'}
    </p>
  );
}

function ServicesForAccount({ accountId, checkingAccount }: { accountId: string; checkingAccount: boolean }) {
  const query = useQuery({
    queryKey: ['organization-sharing-services', accountId],
    queryFn: async ({ signal }) => {
      const services = await api.organizationSharing.services.list(signal);
      if (typeof services?.accountId !== 'string' || normalizeAccountId(services.accountId) !== accountId) {
        throw new ApiError(401, 'Account changed');
      }
      if (!Array.isArray(services.managed) || !Array.isArray(services.work) || !Array.isArray(services.catalog)) {
        throw new Error('Invalid services summary');
      }
      return services;
    },
    retry: false,
    gcTime: 0,
    staleTime: 0,
    refetchOnMount: 'always',
  });
  const [busy, setBusy] = useState(false);
  const [sessionError, setSessionError] = useState<ApiError>();
  const [feedback, setFeedback] = useState<Feedback>();
  const [retry, setRetry] = useState<ServiceOperation>();
  const [confirmation, setConfirmation] = useState<{ value: ServiceConfirmation; revision: number }>();
  const running = useRef(false);
  const feedbackRegion = useRef<HTMLDivElement>(null);
  const confirmationTrigger = useRef<HTMLElement | null>(null);
  const data = query.isSuccess && query.isFetchedAfterMount ? query.data : undefined;
  const refreshing = query.isFetching || checkingAccount;
  const ready = Boolean(data) && !refreshing && !busy;
  const activeConfirmation = ready && confirmation?.revision === query.dataUpdatedAt ? confirmation.value : undefined;

  function requestConfirmation(value: ServiceConfirmation) {
    if (!ready || running.current || retry) return;
    confirmationTrigger.current = document.activeElement as HTMLElement | null;
    setConfirmation({ value, revision: query.dataUpdatedAt });
  }

  async function execute(operation: ServiceOperation) {
    if (!ready || running.current || operation.identity.accountId !== accountId) return;
    running.current = true;
    setBusy(true);
    setConfirmation(undefined);
    setFeedback(undefined);

    try {
      const { command, identity } = operation;
      if (command.action === 'assign') {
        await api.organizationSharing.services.assign({ ...identity, ...command.assignment });
      } else {
        await api.organizationSharing.services.update(command.id, command.action, identity);
      }
      setRetry(undefined);
      const refreshed = await query.refetch();
      if (refreshed.isSuccess) setFeedback({ kind: 'status', text: statusMessages[command.action] });
    } catch (error) {
      const status = error instanceof ApiError ? error.status : undefined;
      if (status === 401 || status === 403) {
        setRetry(undefined);
        setSessionError(new ApiError(status, 'Sign in again'));
      } else if (status === 404 || status === 409) {
        setRetry(undefined);
        const text = operation.command.action === 'assign' && status === 409
          ? 'This change conflicts with the current state. Check the updated roles and service. Withdraw an existing assignment before replacing it.'
          : 'This service or its roles have changed or are unavailable. Check the updated details and try again.';
        setFeedback({ kind: 'error', text });
        await query.refetch();
      } else if (status === 400) {
        setRetry(undefined);
        setFeedback({ kind: 'error', text: 'Check the service and assigned roles, then try again.' });
      } else {
        setRetry(operation);
        setFeedback({ kind: 'error', text: 'Could not confirm the result. Retry action to check or complete the original request.' });
      }
    } finally {
      running.current = false;
      setBusy(false);
    }
  }

  const loadError = sessionError ?? query.error;
  if (loadError instanceof ApiError && (loadError.status === 401 || loadError.status === 403)) {
    return <ServiceLoadError error={loadError} />;
  }

  return (
    <>
      <div className="flex flex-wrap items-center gap-3">
        <Button type="button" variant="outline" className="min-h-10" disabled={busy || refreshing}
          onClick={() => {
            setConfirmation(undefined);
            if (!retry) setFeedback(undefined);
            void query.refetch();
          }}>
          <RefreshCw aria-hidden="true" /> Refresh services
        </Button>
        <div ref={feedbackRegion} tabIndex={-1} className="min-w-0 text-sm focus:outline-none">
          {busy || refreshing ? (
            <p role="status" className="text-muted-foreground">{busy ? 'Updating services…' : 'Loading services…'}</p>
          ) : feedback && (
            <p role={feedback.kind === 'error' ? 'alert' : 'status'} className={feedback.kind === 'error' ? 'text-destructive' : ''}>{feedback.text}</p>
          )}
        </div>
        {retry && (
          <Button type="button" className="min-h-10" disabled={!ready} onClick={() => void execute(retry)}>
            Retry action
          </Button>
        )}
      </div>
      {loadError && <ServiceLoadError error={loadError} />}
      {data && !refreshing && (
        <>
          <section aria-labelledby="service-catalog-heading" className="space-y-3">
            <div className="space-y-1">
              <h4 id="service-catalog-heading" className="flex items-center gap-2 font-semibold">
                <ShieldCheck aria-hidden="true" className="size-4 text-primary" /> Your catalog
              </h4>
              <p className="text-sm text-muted-foreground">Catalog approval lets you see a service summary. Using its tools requires separate access.</p>
            </div>
            {data.catalog.length ? (
              <ul className="grid gap-3 min-[880px]:grid-cols-2">
                {data.catalog.map((item) => (
                  <li key={item.id} className="min-w-0">
                    <Card className="h-full border-l-2 border-primary/55">
                      <CardContent className="space-y-2">
                        <h5 className="font-medium wrap-anywhere">{item.name}</h5>
                        <p className="text-muted-foreground wrap-anywhere">{item.spaceName}</p>
                        <Badge variant="secondary">{serviceModeLabel[item.mode]}</Badge>
                      </CardContent>
                    </Card>
                  </li>
                ))}
              </ul>
            ) : (
              <Card><CardContent className="text-muted-foreground">No approved services have been shared with you.</CardContent></Card>
            )}
          </section>
          <section aria-labelledby="service-workflow-heading" className="space-y-3">
            <h4 id="service-workflow-heading" className="font-semibold">Review workflow</h4>
            {data.work.length ? (
              <ul className="grid gap-3 min-[880px]:grid-cols-2">
                {data.work.map((item) => (
                  <li key={item.id} className="min-w-0">
                    <SharedServiceWorkCard item={item} accountId={accountId} disabled={!ready || Boolean(retry)} onConfirm={requestConfirmation} />
                  </li>
                ))}
              </ul>
            ) : <p className="text-sm text-muted-foreground">You have no services to publish, review or manage.</p>}
          </section>
          {data.managed.length > 0 && (
            <section aria-labelledby="service-manage-heading" className="space-y-3">
              <h4 id="service-manage-heading" className="font-semibold">Manage services</h4>
              {data.managed.map((space) => (
                <AssignServiceRoles key={space.bindingId} space={space} accountId={accountId}
                  disabled={!ready || Boolean(retry)} onConfirm={requestConfirmation} />
              ))}
            </section>
          )}
        </>
      )}
      {activeConfirmation && (
        <ConfirmDialog
          open
          onOpenChange={(open) => { if (!open) setConfirmation(undefined); }}
          title={activeConfirmation.title}
          description={activeConfirmation.description}
          confirmLabel={activeConfirmation.label}
          destructive={activeConfirmation.command.action === 'reject' || activeConfirmation.command.action === 'withdraw'}
          onCloseAutoFocus={(event) => {
            event.preventDefault();
            if (confirmationTrigger.current?.isConnected) {
              confirmationTrigger.current.focus({ preventScroll: true });
            } else {
              feedbackRegion.current?.focus();
            }
          }}
          onConfirm={() => {
            confirmationTrigger.current = null;
            void execute({ command: activeConfirmation.command, identity: { accountId, operationId: crypto.randomUUID() } });
          }}
        >
          <div className="min-w-0 space-y-2 wrap-anywhere">
            <p className="text-sm">{activeConfirmation.audience.spaceName} · Recipient</p>
            {activeConfirmation.audience.name && <p className="text-sm font-medium">{activeConfirmation.audience.name}</p>}
            <code className="block text-xs text-muted-foreground">{activeConfirmation.audience.accountId}</code>
            {activeConfirmation.version && <ServiceVersionDetails {...activeConfirmation.version} />}
          </div>
        </ConfirmDialog>
      )}
    </>
  );
}

import { useCallback, useLayoutEffect, useRef, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import type { FetchStatus } from '@tanstack/react-query';
import { Link } from '@tanstack/react-router';
import { ArrowLeft, LibraryBig, RefreshCw, ShieldCheck } from 'lucide-react';
import { ConfirmDialog } from '@/components/domain/ConfirmDialog';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Card, CardContent } from '@/components/ui/card';
import { formatMessage, useMessages } from '@/i18n';
import { publicationMessages } from '@/i18n/publication';
import type { PublicationMessageKey } from '@/i18n/publication';
import { sharingMessages } from '@/i18n/sharing';
import { api, ApiError } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';
import type { MeDto, SharedServicesDto, SharingOperationIdentity } from '@/types/api';
import { advancePublication, publicationDecision, publicationRetry, usePublicationDecision } from './publicationDecision';
import { useMe } from './hooks';
import { AccountReadPaused } from '@/account/AccountReadPaused';
import { normalizeAccountId } from './organizationSharing';
import { AssignServiceRoles, RecoveryDetails, ServiceTargetDetails, SharedServiceWorkCard } from './SharedServiceWorkflow';
import { approvedServerId, decisionSpaceOwner, recoverWork, recoveryIndex, recoverySpace, resolveRecovery, resolveTarget } from './sharedServiceTargets';
import type { RecoverySelection, ServiceCommand, ServiceConfirmation } from './sharedServiceTargets';

const RETURN_URL = encodeURIComponent('/app/account/services');

const statusMessages = {
  assign: 'rolesAssigned',
  submit: 'serviceSubmitted',
  approve: 'serviceApproved',
  reject: 'serviceRejected',
  withdraw: 'serviceWithdrawn',
} satisfies Record<ServiceCommand['action'], PublicationMessageKey>;

type ServiceOperation = ServiceConfirmation & { identity: SharingOperationIdentity };
type ServiceView = SharedServicesDto & { generation: number; lostTarget: boolean };
type Preparation = {
  selection: RecoverySelection;
  view: ServiceView;
  revision: number;
  accountRevision: number;
  operationId: string;
};
type Feedback = { kind: 'error' | 'status'; message: PublicationMessageKey };

function servicesQueryKey(accountId: string) {
  return ['organization-sharing-services', accountId] as const;
}

export function SharedServicesSection() {
  const t = useMessages(publicationMessages);
  const sharingText = useMessages(sharingMessages);
  const me = useMe();
  const accountId = me.isSuccess && me.data ? normalizeAccountId(me.data.userId) : undefined;
  const refreshAccount = () => me.refetch({ cancelRefetch: false });

  return (
    <section className="min-w-0 max-w-4xl space-y-6" aria-labelledby="shared-services-heading">
      <header className="space-y-2">
        <Link to="/account/sharing" className="inline-flex min-h-8 items-center gap-2 rounded text-sm text-primary underline-offset-4 hover:underline focus-visible:outline-2 focus-visible:outline-ring">
          <ArrowLeft aria-hidden="true" className="size-4" /> {t.backToSharing}
        </Link>
        <h3 id="shared-services-heading" className="flex items-center gap-2 text-xl font-semibold tracking-tight">
          <LibraryBig aria-hidden="true" className="size-5 text-primary" /> {sharingText.services}
        </h3>
        <p className="text-sm text-muted-foreground">{t.servicesIntro}</p>
      </header>
      {accountId ? <ServicesForAccount key={accountId} accountId={accountId}
        accountFetchStatus={me.fetchStatus} refreshAccount={refreshAccount} /> : (
        me.isPaused ? <AccountReadPaused onRetry={refreshAccount} /> :
        me.isPending ? <p role="status" className="text-sm text-muted-foreground">{t.checkingAccount}</p> : (
          <div className="space-y-3">
            <ServiceLoadError error={me.error} />
            {!(me.error instanceof ApiError && [401, 403].includes(me.error.status)) && (
              <Button type="button" variant="outline" className="min-h-10" disabled={me.isFetching} onClick={() => void refreshAccount()}>
                <RefreshCw aria-hidden="true" /> {t.refresh}
              </Button>
            )}
          </div>
        )
      )}
    </section>
  );
}

function ServiceLoadError({ error }: { error: unknown }) {
  const t = useMessages(publicationMessages);
  const sharingText = useMessages(sharingMessages);
  const status = error instanceof ApiError ? error.status : undefined;
  if (status === 401 || status === 403) {
    return (
      <Card>
        <CardContent className="space-y-3">
          <p role="alert">{t.signInForServices}</p>
          <Button asChild className="min-h-10">
            <a href={`/signin/korat?returnUrl=${RETURN_URL}`}>{sharingText.continueSso}</a>
          </Button>
        </CardContent>
      </Card>
    );
  }
  return (
    <p role="alert" className="text-sm text-destructive">
      {status === 404 ? t.catalogUnavailable : t.loadFailed}
    </p>
  );
}

function ServicesForAccount({ accountId, accountFetchStatus, refreshAccount }: {
  accountId: string;
  accountFetchStatus: FetchStatus;
  refreshAccount: () => Promise<unknown>;
}) {
  const t = useMessages(publicationMessages);
  const sharingText = useMessages(sharingMessages);
  const queryClient = useQueryClient();
  const decision = usePublicationDecision(accountId);
  const query = useQuery({
    queryKey: servicesQueryKey(accountId),
    queryFn: async ({ signal }) => {
      const started = publicationDecision(queryClient, accountId);
      if (!started) throw new ApiError(401, 'Account changed');
      const { generation } = started;
      function forgetRetry() {
        if (started?.retry && !signal.aborted) {
          advancePublication(queryClient, accountId, started, { generation, pending: false });
        }
      }
      try {
        const services = await api.organizationSharing.services.list(signal);
        if (typeof services?.accountId !== 'string' || normalizeAccountId(services.accountId) !== accountId) {
          throw new ApiError(401, 'Account changed');
        }
        if (!Array.isArray(services.managed) || !Array.isArray(services.work) || !Array.isArray(services.catalog)) {
          throw new Error('Invalid services summary');
        }
        const lostTarget = Boolean(started.retry && !resolveTarget(services, accountId, started.retry, true));
        if (lostTarget) forgetRetry();
        return { ...services, generation, lostTarget };
      } catch (error) {
        if (error instanceof ApiError && [401, 403].includes(error.status)) forgetRetry();
        throw error;
      }
    },
    retry: false,
    gcTime: 0,
    staleTime: 0,
    refetchOnMount: 'always',
    refetchOnWindowFocus: false,
  });
  const [foreground, setForeground] = useState(() => document.visibilityState !== 'hidden');
  const [localBusy, setBusy] = useState(false);
  const [sessionError, setSessionError] = useState<ApiError>();
  const [localFeedback, setFeedback] = useState<Feedback>();
  const [localRetry, setRetry] = useState<ServiceOperation>();
  const [preparation, setPreparation] = useState<Preparation>();
  const [confirmation, setConfirmation] = useState<{ value: ServiceConfirmation; revision: number }>();
  const mounted = useRef(false);
  const running = useRef(false);
  const visibilityEpoch = useRef(0);
  const feedbackRegion = useRef<HTMLDivElement>(null);
  const confirmationTrigger = useRef<HTMLElement | null>(null);
  const busy = localBusy || decision.pending;
  const data = query.isSuccess && query.isFetchedAfterMount && !decision.pending &&
    query.data.generation === decision.generation ? query.data : undefined;
  const retry = decision.retry ?? localRetry;
  const feedback: Feedback | undefined = decision.retry ? { kind: 'error', message: 'ambiguousResult' }
    : data?.lostTarget ? { kind: 'error', message: 'ambiguousUnavailable' } : localFeedback;
  const paused = query.isPaused || accountFetchStatus === 'paused';
  const refreshing = !foreground || query.isFetching || accountFetchStatus === 'fetching';
  const ready = Boolean(data) && !paused && !refreshing && !busy;

  const recheckServices = useCallback(() => {
    const scope = { queryKey: servicesQueryKey(accountId), exact: true };
    // Explicitly cancel even the first GET, which a refetch can otherwise join.
    void queryClient.cancelQueries(scope);
    return queryClient.refetchQueries({ ...scope, type: 'active' });
  }, [accountId, queryClient]);

  useLayoutEffect(() => {
    mounted.current = true;
    function recheck() {
      setConfirmation(undefined);
      setPreparation(undefined);
      setFeedback(current => current?.message === 'reviewPrepared' ? { kind: 'status', message: 'serviceWithdrawn' } : current);
      void recheckServices();
    }
    function visibilityChanged() {
      visibilityEpoch.current++;
      const visible = document.visibilityState === 'visible';
      setForeground(visible);
      if (visible) recheck();
    }
    function pageRestored(event: PageTransitionEvent) {
      if (!event.persisted) return;
      visibilityEpoch.current++;
      setForeground(document.visibilityState !== 'hidden');
      recheck();
    }
    document.addEventListener('visibilitychange', visibilityChanged);
    window.addEventListener('pageshow', pageRestored);
    return () => {
      mounted.current = false;
      document.removeEventListener('visibilitychange', visibilityChanged);
      window.removeEventListener('pageshow', pageRestored);
    };
  }, [recheckServices]);

  const resolvedRetry = ready && data && retry
    ? ('recovery' in retry && retry.recovery
      ? resolveRecovery(data, accountId, retry.recovery)?.target
      : resolveTarget(data, accountId, retry, true))
    : undefined;
  if (ready && localRetry && !resolvedRetry) {
    setRetry(undefined);
    setFeedback({ kind: 'error', message: 'ambiguousUnavailable' });
  }

  const cachedView = queryClient.getQueryState<ServiceView>(servicesQueryKey(accountId));
  const cachedAccount = queryClient.getQueryState<MeDto>(queryKeys.auth.me());
  const preparedCurrent = preparation && cachedView?.status === 'success' && cachedView.fetchStatus === 'idle' &&
    cachedView.data === preparation.view && cachedView.dataUpdatedAt === preparation.revision &&
    cachedAccount?.status === 'success' && cachedAccount.fetchStatus === 'idle' &&
    cachedAccount.dataUpdateCount === preparation.accountRevision &&
    typeof cachedAccount.data?.userId === 'string' && normalizeAccountId(cachedAccount.data.userId) === accountId && foreground;
  if (preparation && !preparedCurrent) {
    setPreparation(undefined);
    if (localFeedback?.message === 'reviewPrepared') setFeedback({ kind: 'status', message: 'serviceWithdrawn' });
  }
  const activePreparation = ready && preparedCurrent && data === preparation.view ? preparation : undefined;
  const recovery = data && recoveryIndex(data, accountId);

  const currentConfirmation = ready && data && confirmation?.revision === query.dataUpdatedAt
    ? confirmation.value.recovery
      ? resolveRecovery(data, accountId, confirmation.value.recovery)?.target
      : resolveTarget(data, accountId, confirmation.value)
    : undefined;
  if (confirmation && !currentConfirmation) setConfirmation(undefined);
  const activeConfirmation = confirmation && currentConfirmation
    ? { ...confirmation.value, target: currentConfirmation } : undefined;
  const confirmationAction = activeConfirmation?.command.action;
  const withdrawal = activeConfirmation?.command.action === 'withdraw' ? activeConfirmation.command : undefined;

  function requestConfirmation(value: ServiceConfirmation, trigger?: HTMLElement) {
    if (!ready || running.current || retry) return;
    if (preparation && (value.command.action !== 'assign' ||
      value.command.assignment.bindingId !== preparation.selection.bindingId)) {
      setPreparation(undefined);
      setFeedback({ kind: 'status', message: 'serviceWithdrawn' });
    }
    confirmationTrigger.current = trigger ?? (document.activeElement as HTMLElement | null);
    setConfirmation({ value, revision: query.dataUpdatedAt });
  }

  function currentView() {
    const account = queryClient.getQueryState<MeDto>(queryKeys.auth.me());
    const list = queryClient.getQueryState(servicesQueryKey(accountId));
    return ready && !running.current && account?.status === 'success' && account.fetchStatus === 'idle' &&
      typeof account.data?.userId === 'string' && normalizeAccountId(account.data.userId) === accountId &&
      list?.status === 'success' && list.fetchStatus === 'idle' && list.data === data;
  }

  function dismissRetry() {
    if (!decision.retry || !currentView()) return;
    if (advancePublication(queryClient, accountId, decision, { generation: decision.generation + 1, pending: false })) {
      setFeedback(undefined);
      void recheckServices();
    }
  }

  async function execute(operation: ServiceOperation, isRetry = false) {
    if (!ready || running.current || operation.identity.accountId !== accountId) return;
    const { command, identity, target, recovery } = operation;
    if (recovery && (command.action !== 'withdraw' || command.id !== recovery.publicationId || !currentView())) return;
    const epoch = visibilityEpoch.current;
    const recoveryScope = () => mounted.current && epoch === visibilityEpoch.current &&
      document.visibilityState !== 'hidden' && publicationDecision(queryClient, accountId) === decision;

    // A stale cache or another account must never authorize preparation.
    async function readRecoveryView() {
      if (!recoveryScope()) return;
      const previousAccount = queryClient.getQueryState<MeDto>(queryKeys.auth.me());
      await refreshAccount();
      if (!recoveryScope()) return;
      const account = queryClient.getQueryState<MeDto>(queryKeys.auth.me());
      if (account?.status !== 'success' || account.fetchStatus !== 'idle' ||
        account.dataUpdateCount === previousAccount?.dataUpdateCount ||
        typeof account.data?.userId !== 'string' || normalizeAccountId(account.data.userId) !== accountId) return;
      const scope = { queryKey: servicesQueryKey(accountId), exact: true };
      await queryClient.cancelQueries(scope);
      const previousView = queryClient.getQueryState<ServiceView>(servicesQueryKey(accountId));
      if (!recoveryScope()) return;
      await queryClient.refetchQueries({ ...scope, type: 'active' }, { throwOnError: true });
      const latestAccount = queryClient.getQueryState<MeDto>(queryKeys.auth.me());
      const list = queryClient.getQueryState<ServiceView>(servicesQueryKey(accountId));
      if (recoveryScope() && account === latestAccount && list?.status === 'success' && list.fetchStatus === 'idle' &&
        list.dataUpdateCount !== previousView?.dataUpdateCount && list.data?.generation === decision.generation) {
        return { view: list.data, revision: list.dataUpdatedAt, accountRevision: account.dataUpdateCount };
      }
    }
    const review = command.action === 'approve' || command.action === 'reject'
      ? publicationRetry({ action: command.action, id: command.id }, target, identity.operationId) : undefined;
    if (decision.retry && (command !== decision.retry.command || identity !== decision.retry.identity)) return;
    if (review && (!currentView() || !data || !resolveTarget(data, accountId, review, Boolean(decision.retry)))) return;
    const pending = review && advancePublication(queryClient, accountId, decision, {
      generation: decision.generation, pending: true,
    });
    if (review && !pending) return;
    running.current = true;
    setBusy(true);
    setConfirmation(undefined);
    setPreparation(undefined);
    setFeedback(undefined);

    let writeStarted = false;
    let acknowledged = false;
    let recheckAfterWrite = true;
    let uncertain = false;
    try {
      if (recovery) {
        const fresh = await readRecoveryView();
        const match = fresh && resolveRecovery(fresh.view, accountId, recovery);
        if (!match || !recoveryScope() || match.target.name !== target.name) {
          setRetry(undefined);
          setFeedback({ kind: 'error', message: 'preparationChanged' });
          return;
        }
      }
      writeStarted = true;
      if (command.action === 'assign') {
        await api.organizationSharing.services.assign({ ...identity, ...command.assignment });
      } else {
        await api.organizationSharing.services.update(command.id, command.action, identity);
      }
      acknowledged = true;
      setRetry(undefined);
      setFeedback({ kind: 'status', message: statusMessages[command.action] });
      if (recovery && !isRetry) {
        const fresh = await readRecoveryView();
        if (fresh) recheckAfterWrite = false;
        if (fresh && recoveryScope() && !fresh.view.work.some(item => item.id === recovery.publicationId) &&
          recoverySpace(fresh.view, accountId, recovery)?.canPrepare) {
          setPreparation({ ...fresh, selection: recovery, operationId: identity.operationId });
          setFeedback({ kind: 'status', message: 'reviewPrepared' });
        } else {
          setFeedback({ kind: 'error', message: 'withdrawalConfirmedWithoutForm' });
        }
      }
    } catch (error) {
      const status = error instanceof ApiError ? error.status : undefined;
      if (status === 401 || status === 403) {
        // The mounted view handles its own SSO failure. After navigation,
        // the active view for this account needs to verify its own session.
        if (mounted.current) {
          recheckAfterWrite = false;
          setRetry(undefined);
          setSessionError(new ApiError(status, 'Sign in again'));
        }
      } else if (recovery && acknowledged) {
        setRetry(undefined);
        setFeedback({ kind: 'error', message: 'withdrawalConfirmedWithoutForm' });
      } else if (status === 404 || status === 409) {
        setRetry(undefined);
        const message = operation.command.action === 'assign' && status === 409 ? 'rolesConflict' : 'serviceChanged';
        setFeedback({ kind: 'error', message });
      } else if (status === 400) {
        setRetry(undefined);
        setFeedback({ kind: 'error', message: 'invalidRoles' });
      } else if (recovery && (!writeStarted || !recoveryScope())) {
        setRetry(undefined);
        setFeedback({ kind: 'error', message: 'preparationChanged' });
      } else {
        uncertain = true;
        if (!review) {
          setRetry(operation);
          setFeedback({ kind: 'error', message: 'ambiguousResult' });
        }
      }
    } finally {
      const settled = !pending || advancePublication(queryClient, accountId, pending, {
        generation: pending.generation + 1, pending: false, retry: uncertain ? review : undefined,
      });
      if (settled && recheckAfterWrite) await recheckServices();
      running.current = false;
      setBusy(false);
    }
  }

  const loadError = sessionError ?? query.error;
  if (loadError instanceof ApiError && (loadError.status === 401 || loadError.status === 403)) {
    return <ServiceLoadError error={loadError} />;
  }
  if (paused) {
    const onRetry = accountFetchStatus === 'paused' ? refreshAccount : () => query.refetch({ cancelRefetch: false });
    return <AccountReadPaused onRetry={onRetry} />;
  }

  return (
    <>
      <div className="flex flex-wrap items-center gap-3">
        <Button type="button" variant="outline" className="min-h-10" disabled={busy || refreshing}
          onClick={() => {
            setConfirmation(undefined);
            setPreparation(undefined);
            if (!retry) setFeedback(undefined);
            void query.refetch();
          }}>
          <RefreshCw aria-hidden="true" /> {t.refresh}
        </Button>
        <div ref={feedbackRegion} tabIndex={-1} className="min-w-0 text-sm focus:outline-none">
          {busy || refreshing ? (
            <p role="status" className="text-muted-foreground">{decision.pending ? t.reviewPending : busy ? t.updating : t.loading}</p>
          ) : feedback && (feedback.kind === 'error' || data) && (
            <p role={feedback.kind === 'error' ? 'alert' : 'status'} className={feedback.kind === 'error' ? 'text-destructive' : ''}>
              {feedback.message === 'ambiguousResult' && !resolvedRetry ? t.ambiguousRefresh : t[feedback.message]}
            </p>
          )}
        </div>
      </div>
      {retry && resolvedRetry && (
        <Card>
          <CardContent className="min-w-0 space-y-3">
            <h4 className="font-semibold wrap-anywhere">{formatMessage(t.retryTarget, {
              action: retry.command.action === 'assign' ? t.assignRoles : t[retry.command.action],
              name: resolvedRetry.name ?? t.unavailableService,
            })}</h4>
            <ServiceTargetDetails target={resolvedRetry} accountId={accountId}
              spaceOwner={data && decisionSpaceOwner(data, accountId, retry.command)} />
            <Button type="button" className="min-h-10" onClick={() => void execute({ ...retry, target: resolvedRetry }, true)}>
              {sharingText.retry}
            </Button>
            {decision.retry && (
              <Button type="button" variant="outline" className="flex h-auto min-h-10 max-w-full whitespace-normal" onClick={dismissRetry}>
                {t.dismissRetry}
              </Button>
            )}
          </CardContent>
        </Card>
      )}
      {loadError && <ServiceLoadError error={loadError} />}
      {data && !refreshing && (
        <>
          <section aria-labelledby="service-catalog-heading" className="space-y-3">
            <div className="space-y-1">
              <h4 id="service-catalog-heading" className="flex items-center gap-2 font-semibold">
                <ShieldCheck aria-hidden="true" className="size-4 text-primary" /> {t.yourCatalog}
              </h4>
              <p className="text-sm text-muted-foreground">{t.catalogExplanation}</p>
            </div>
            {data.catalog.length ? (
              <ul className="grid gap-3 min-[880px]:grid-cols-2">
                {data.catalog.map((item) => (
                  <li key={item.id} className="min-w-0">
                    <Card className="h-full border-l-2 border-primary/55">
                      <CardContent className="space-y-2">
                        <h5 className="font-medium wrap-anywhere">{item.name}</h5>
                        <p className="text-muted-foreground wrap-anywhere">{item.spaceName}</p>
                        <Badge variant="secondary">{t[item.mode]}</Badge>
                      </CardContent>
                    </Card>
                  </li>
                ))}
              </ul>
            ) : (
              <Card><CardContent className="text-muted-foreground">{t.emptyCatalog}</CardContent></Card>
            )}
          </section>
          <section aria-labelledby="service-workflow-heading" className="space-y-3">
            <h4 id="service-workflow-heading" className="font-semibold">{t.reviewWorkflow}</h4>
            {data.work.length ? (
              <ul className="grid gap-3 min-[880px]:grid-cols-2">
                {data.work.map((item) => (
                  <li key={item.id} className="min-w-0">
                    <SharedServiceWorkCard item={item} accountId={accountId} disabled={!ready || Boolean(retry)}
                      showReviewOwner={ready} onConfirm={requestConfirmation}
                      approvedServerId={ready && !retry && recovery ? approvedServerId(data, accountId, item, recovery) : undefined}
                      recovery={recovery && recoverWork(data, accountId, item, recovery)} />
                  </li>
                ))}
              </ul>
            ) : <p className="text-sm text-muted-foreground">{t.noWork}</p>}
          </section>
          {data.managed.length > 0 && (
            <section aria-labelledby="service-manage-heading" className="space-y-3">
              <h4 id="service-manage-heading" className="font-semibold">{t.manageServices}</h4>
              {data.managed.filter(space => recovery?.bindings.has(space.bindingId)).map((space) => {
                const prepared = activePreparation?.selection.bindingId === space.bindingId ? activePreparation : undefined;
                return <AssignServiceRoles key={prepared ? prepared.operationId : space.bindingId}
                  space={space} accountId={accountId} disabled={!ready || Boolean(retry)}
                  multipleSpaces={data.managed.length > 1}
                  preparation={prepared?.selection} onCancelPreparation={() => {
                    setPreparation(undefined);
                    setFeedback(undefined);
                  }} onConfirm={requestConfirmation} />;
              })}
            </section>
          )}
        </>
      )}
      {activeConfirmation && confirmationAction && (
        <ConfirmDialog
          open
          onOpenChange={(open) => {
            if (!open) {
              setConfirmation(undefined);
              if (preparation) {
                setPreparation(undefined);
                setFeedback({ kind: 'status', message: 'serviceWithdrawn' });
              }
            }
          }}
          title={formatMessage(t[`${confirmationAction}Title`], {
            name: activeConfirmation.target.name ?? (activeConfirmation.recovery ? t.originalService : t.unavailableService),
          })}
          description={withdrawal ? formatMessage(t.withdrawDescription, { id: withdrawal.id }) : t[`${confirmationAction}Description`]}
          confirmLabel={activeConfirmation.recovery ? t.prepareWithdraw :
            confirmationAction === 'assign' ? t.assignRoles : t[confirmationAction]}
          focusTitleOnOpen
          destructive={confirmationAction === 'reject' || confirmationAction === 'withdraw'}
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
            void execute({ ...activeConfirmation, identity: { accountId, operationId: crypto.randomUUID() } });
          }}
        >
          <ServiceTargetDetails target={activeConfirmation.target} accountId={accountId}
            spaceOwner={data && decisionSpaceOwner(data, accountId, activeConfirmation.command)} />
          {activeConfirmation.recovery && <RecoveryDetails selection={activeConfirmation.recovery} />}
        </ConfirmDialog>
      )}
    </>
  );
}

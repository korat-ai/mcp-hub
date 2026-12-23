import { useId } from 'react';
import { useMessages, formatMessage } from '@/i18n';
import { accessMessages } from '@/i18n/access';
import { overviewMessages } from '@/i18n/overview';
import { BookOpen, Check, ChevronRight, Clock, KeyRound, Layers, UserRound, X } from 'lucide-react';
import { Link } from '@tanstack/react-router';
import { Button } from '@/components/ui/button';
import { relativeFromNow } from '@/lib/time';
import { getIdValue } from '@/lib/api';
import type { ServerAvailability } from '@/lib/presence';
import type { AccessRequestSummaryDto } from '@/types/api';
import { EntityLink } from '@/components/domain/EntityLink';
import { DefinitionChangeNotice } from '@/components/domain/DefinitionChangeNotice';

interface Props {
  request: AccessRequestSummaryDto;
  onApprove: () => void;
  onDeny: () => void;
  disabled?: boolean;
  approvePending: boolean;
  denyPending: boolean;
  nowMs?: number;
  /** One pending request is given the full decision panel; multiple use compact rows. */
  focused?: boolean;
  spaceName?: string;
  serverAvailability?: ServerAvailability;
  outcome?: 'approved' | 'denied';
  failure?: 'approve' | 'deny';
  showClientId?: boolean;
  showServerId?: boolean;
  showRequestId?: boolean;
}

export function AccessRequestCard({
  request, onApprove, onDeny, disabled, approvePending, denyPending, nowMs, focused = false,
  spaceName, serverAvailability, outcome, failure, showClientId, showServerId, showRequestId,
}: Props) {
  const t = useMessages(accessMessages);
  const v = useMessages(overviewMessages);
  const identityDescription = useId();
  const requestDescription = useId();
  const requestId = getIdValue(request.id);
  const agentId = getIdValue(request.consumerId);
  const serverId = getIdValue(request.mcpServerId);
  const anyPending = approvePending || denyPending;
  const needsReview = request.hasDefinitionChange || Boolean(request.definitionChange);
  const agent = (
    <EntityLink name={request.consumerDisplayName} rawId={agentId}
      to="/grants" search={{ agent: agentId }} />
  );
  const server = (
    <EntityLink name={request.mcpServerDisplayName} rawId={serverId}
      to="/grants" search={{ server: serverId }} />
  );

  const clientIdentifier = showClientId && <small className="request-identity-id">{agentId}</small>;
  const serverIdentifier = showServerId && <small className="request-identity-id">{serverId}</small>;
  const describedBy = `${identityDescription} ${requestDescription}`;

  const warning = serverAvailability === 'NeedsReauth'
    ? formatMessage(v.oauthWarning, { server: request.mcpServerDisplayName ?? serverId })
    : serverAvailability === 'Disabled' ? v.disabledHint
    : serverAvailability === 'Unavailable' ? v.unavailableHint
    : undefined;

  return (
    <article className={focused ? 'request-decision request-decision-focus' : 'request-decision request-decision-row'}>
      <header className="request-decision-header">
        <span className={outcome === 'approved' ? 'request-status request-status-approved' : outcome === 'denied' ? 'request-status request-status-denied' : 'request-status'}>
          {outcome === 'approved' ? <Check aria-hidden="true" /> : outcome === 'denied' ? <X aria-hidden="true" /> : <Clock aria-hidden="true" />}
          {outcome === 'approved' ? v.approvingDone : outcome === 'denied' ? v.denyingDone : v.waitingDecision}
        </span>
        <time className="request-decision-time" dateTime={request.requestedAt}>
          {formatMessage(t.requestTime, { time: relativeFromNow(request.requestedAt, nowMs) })}
        </time>
      </header>
      {focused && (
        <div className="request-decision-title">
          <p>{v.request}</p>
          <h1>{outcome === 'approved' ? v.approvingDone : outcome === 'denied' ? v.denyingDone : needsReview ? v.reviewQuestion : v.allowQuestion}</h1>
        </div>
      )}

      {focused ? (
        <div className="request-identities" id={identityDescription}>
          <div className="request-identity">
            <span className="request-identity-icon"><UserRound aria-hidden="true" /></span>
            <div><span>{v.client}</span><strong>{agent}</strong>{clientIdentifier}</div>
          </div>
          <div className="request-identity">
            <span className="request-identity-icon"><BookOpen aria-hidden="true" /></span>
            <div><span>{v.server}</span><strong>{server}</strong>{serverIdentifier}</div>
          </div>
        </div>
      ) : (
        <div className="request-queue-identity font-semibold" id={identityDescription}>
          <span>{agent}{clientIdentifier}</span>{' → '}<span>{server}{serverIdentifier}</span>
        </div>
      )}

      <div className="request-scope">
        {spaceName && (
          <span className="request-space"><Layers aria-hidden="true" /> {t.space} <strong>{spaceName}</strong></span>
        )}
        <span>{v.wholeServer}</span>
      </div>
      <p className="request-grant-scope">{v.grantScope}{' '}<Link to="/grants">{t.permissions}</Link>.</p>

      {!outcome && (needsReview ? (
        <div className="request-review">
          {request.definitionChange
            ? <DefinitionChangeNotice change={request.definitionChange} />
            : <p className="text-sm font-semibold text-destructive">{t.changed}</p>}
          <Button asChild className="request-action">
            <Link to="/approve/$requestId" params={{ requestId }}>{t.compare}</Link>
          </Button>
        </div>
      ) : (
        <div className="request-actions">
          <Button
            className="request-action"
            type="button"
            aria-label={v.approve}
            aria-describedby={describedBy}
            disabled={disabled || anyPending}
            onClick={onApprove}
          >
            <Check aria-hidden="true" />
            {approvePending ? t.approving : v.approve}
          </Button>
          <Button
            variant="outline"
            className="request-action request-deny"
            type="button"
            aria-label={t.deny}
            aria-describedby={describedBy}
            disabled={disabled || anyPending}
            onClick={onDeny}
          >
            <X aria-hidden="true" />
            {denyPending ? v.denying : t.deny}
          </Button>
        </div>
      ))}
      {failure && !outcome && (
        <p className="request-error" role="alert">{failure === 'approve' ? t.approvalFailed : t.denyFailed}</p>
      )}
      {warning && <p className="request-warning"><KeyRound aria-hidden="true" />{warning}</p>}

      <div className="request-detail">
        <div className="request-publisher" id={requestDescription}>
          {request.publisherNodeName ? (
            <span>{t.publisher} <strong>{request.publisherNodeName}</strong></span>
          ) : (
            <span title={t.cloudHint}>{t.cloud}</span>
          )}
          <span className="request-id" title={requestId}>· {showRequestId ? requestId : requestId.slice(0, 8)}</span>
        </div>
        <Link className="request-detail-link" to="/approve/$requestId" params={{ requestId }}>
          <span>{t.openRequest}</span>
          <ChevronRight aria-hidden="true" />
        </Link>
      </div>
    </article>
  );
}

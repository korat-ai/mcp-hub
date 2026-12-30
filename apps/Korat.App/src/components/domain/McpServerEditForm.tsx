import { useLayoutEffect, useRef, useState } from 'react';
import { formatMessage, useMessages } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { Button } from '@/components/ui/button';
import { Card } from '@/components/ui/card';
import { Field, HttpMcpServerFields, TextInput } from '@/components/domain/HttpMcpServerFields';
import { SecretInput } from '@/components/domain/SecretInput';
import { editFailure, useEditHttpMcpServer } from '@/hooks/useEditHttpMcpServer';
import { getIdValue } from '@/lib/api';
import {
  httpMcpServerPatch, missingInEdits, movesToAnotherHost, needsSecret, savedSettings,
  type HttpMcpServerEdits, type ServerMessageKey,
} from '@/lib/httpMcpServer';
import type { McpServerDto } from '@/types/api';
import type { PatchHttpMcpServerRequest } from '@/types/mcpServers';

interface Outcome {
  saved: ServerMessageKey[];
  notSaved: ServerMessageKey[];
  signInFailed: ServerMessageKey | null;
}

/** A client is not here: the hub keeps it only after the owner has signed in. */
const LABELS = {
  displayName: 'name',
  remoteUrl: 'remoteUrl',
  authMode: 'auth',
  authHeaderName: 'headerName',
  secret: 'secret',
} as const satisfies Partial<Record<keyof PatchHttpMcpServerRequest, ServerMessageKey>>;

const sentLabels = (changes: PatchHttpMcpServerRequest) =>
  (Object.keys(LABELS) as (keyof typeof LABELS)[]).filter((key) => changes[key] !== undefined).map((key) => LABELS[key]);

/** What the owner has to know before saving. It depends on what was changed. */
function effects(changes: PatchHttpMcpServerRequest, oauth: boolean): ServerMessageKey[] {
  const connection = changes.remoteUrl ?? changes.authMode ?? changes.authHeaderName;
  const signsIn = oauth && (changes.remoteUrl ?? changes.authMode ?? changes.clientId);
  return [
    connection === undefined ? 'effectKeep' : 'effectSuspend',
    ...(changes.displayName === undefined ? [] : ['effectToolNames' as const]),
    ...(signsIn ? ['effectSignIn' as const] : []),
    'effectEmployees',
  ];
}

interface Props {
  server: McpServerDto;
  suspended: boolean;
  canSubmit: boolean;
  deliverResult: (deliver: () => void, unavailable?: () => void) => () => void;
  onSaved: () => void;
}

/**
 * Edits an HTTP server. Only what the owner has touched is kept here, the rest comes from the hub, also
 * while the form is open. A secret stays in this form until it is saved, and is never shown again.
 */
export function McpServerEditForm({ server, suspended, canSubmit, deliverResult, onSaved }: Props) {
  const t = useMessages(serversMessages);
  const [edits, setEdits] = useState<HttpMcpServerEdits>({});
  const [refused, setRefused] = useState<ServerMessageKey | null>(null);
  const [outcome, setOutcome] = useState<Outcome | null>(null);
  // A sign-in that has begun stays on offer while the owner saves the rest.
  const [signInUrl, setSignInUrl] = useState<string | null>(null);
  const save = useEditHttpMcpServer(deliverResult);
  const deferredResult = useRef<() => void>(undefined);
  // Leaving the form must also cancel any navigation from its deferred reply.
  useLayoutEffect(() => () => deferredResult.current?.(), []);

  const settings = { ...savedSettings(server), ...edits };
  const changes = httpMcpServerPatch(server, edits);
  const changed = Object.keys(changes).length > 0;
  const missing = missingInEdits(server, edits);
  const secretChoice = edits.secretChoice ?? 'keep';
  const otherHost = movesToAnotherHost(server, edits);

  function edit(patch: HttpMcpServerEdits) {
    setRefused(null);
    setOutcome(null);
    setEdits((before) => ({ ...before, ...patch }));
  }

  function handleSubmit(event: React.FormEvent) {
    event.preventDefault();
    if (!canSubmit || save.isPending || missing || !changed) return;
    deferredResult.current?.();
    const labels = sentLabels(changes);
    const suppliedClient = !!changes.clientId;
    setRefused(null);
    setOutcome(null);
    save.mutate({ serverId: getIdValue(server.id), displayName: server.displayName, changes }, {
      onSuccess: ({ answer, notSaved }) => {
        save.reset();
        deferredResult.current = deliverResult(() => {
          const { connect } = answer;
          const url = connect ? connect.authorizeUrl : answer.authMode === 'oauth' ? signInUrl : null;
          if (notSaved.length === 0 && url) {
            window.location.href = url;
            return;
          }
          if (notSaved.length === 0 && !connect) {
            onSaved();
            return;
          }
          setSignInUrl(url);
          setOutcome({
            saved: labels.filter((label) => !notSaved.includes(label)),
            notSaved,
            signInFailed: !connect || url ? null : suppliedClient ? 'signInNotStartedClient' : 'signInNotStarted',
          });
          // What has reached its place is not sent again.
          setEdits((before) => ({
            ...before,
            ...(!notSaved.includes('secret') && { secret: undefined, secretChoice: undefined }),
            ...(connect?.authorizeUrl && { clientId: undefined, clientSecret: undefined }),
          }));
        }, () => setRefused('saveUnconfirmed'));
      },
      onError: (error) => {
        save.reset();
        const reason = editFailure(error);
        deferredResult.current = deliverResult(() => setRefused(reason), () => setRefused(
          reason === 'saveOffline' ? reason : 'saveUnconfirmed',
        ));
      },
    });
  }

  if (suspended) return null;

  const list = (labels: ServerMessageKey[]) => labels.map((label) => t[label]).join(', ');

  return (
    <Card className="max-w-2xl p-3 sm:p-5">
      {/* The fields stay as they are while saving: the hub answers for what was sent. */}
      <form onSubmit={handleSubmit}>
        <fieldset disabled={save.isPending} className="flex min-w-0 flex-col gap-4">
          <HttpMcpServerFields settings={settings} onChange={edit} onUrlInvalid={() => setRefused('invalidUrl')} />

          {needsSecret(settings.authMode) && server.hasSecret && (
            <fieldset className="flex min-w-0 flex-col gap-1.5">
              <legend className="mb-1.5 text-sm font-medium">{t.secret}</legend>
              <p className="text-xs text-muted-foreground wrap-anywhere">
                {formatMessage(t.secretStored, { hint: server.secretHint ?? '…' })}
              </p>
              {([['keep', t.secretKeep], ['replace', t.secretReplace], ['remove', t.secretRemove]] as const).map(([choice, label]) => (
                <label key={choice} className="flex w-fit items-center gap-2 text-sm">
                  <input
                    type="radio"
                    name="mcp-http-secret-choice"
                    checked={secretChoice === choice}
                    onChange={() => edit({ secretChoice: choice })}
                  />
                  {label}
                </label>
              ))}
              {secretChoice === 'remove' && <p className="text-xs text-muted-foreground">{t.secretRemoveHint}</p>}
              {secretChoice === 'keep' && otherHost && <p className="text-xs text-destructive">{t.secretNewHost}</p>}
            </fieldset>
          )}

          {needsSecret(settings.authMode) && (!server.hasSecret || secretChoice === 'replace') && (
            <Field label={settings.authMode === 'bearer' ? t.bearerValue : t.headerValue} htmlFor="mcp-http-secret">
              <SecretInput id="mcp-http-secret" value={edits.secret ?? ''} onChange={(secret) => edit({ secret })} />
            </Field>
          )}

          {settings.authMode === 'oauth' && (
            <>
              <Field label={t.clientId} htmlFor="mcp-http-client-id" hint={t.clientHint}>
                <TextInput
                  id="mcp-http-client-id"
                  value={edits.clientId ?? ''}
                  onChange={(event) => edit({ clientId: event.target.value })}
                />
              </Field>
              <Field label={t.clientSecret} htmlFor="mcp-http-client-secret">
                <SecretInput
                  id="mcp-http-client-secret"
                  value={edits.clientSecret ?? ''}
                  onChange={(clientSecret) => edit({ clientSecret })}
                />
              </Field>
            </>
          )}

          <div role="status">
            {changed && !outcome && (
              <div className="space-y-1.5 rounded-md border border-border bg-muted/40 px-3 py-2 text-sm wrap-anywhere">
                <p className="font-semibold">{t.effects}</p>
                <ul className="list-disc space-y-1 pl-4">
                  {effects(changes, settings.authMode === 'oauth').map((key) => <li key={key}>{t[key]}</li>)}
                </ul>
              </div>
            )}
          </div>

          {refused && <p role="alert" className="text-sm text-destructive wrap-anywhere">{t[refused]}</p>}
          {outcome && (
            <div role="alert" className="space-y-1.5 rounded-md border border-destructive/40 bg-destructive/5 px-3 py-2 text-sm wrap-anywhere">
              {outcome.saved.length > 0 && <p>{formatMessage(t.savedList, { fields: list(outcome.saved) })}</p>}
              {outcome.notSaved.length > 0 && (
                <>
                  <p className="font-semibold text-destructive">{formatMessage(t.notSavedList, { fields: list(outcome.notSaved) })}</p>
                  <p>{t.notSavedHint}</p>
                </>
              )}
              {outcome.signInFailed && <p className="font-semibold text-destructive">{t[outcome.signInFailed]}</p>}
            </div>
          )}
          {signInUrl && <a className="w-fit text-sm font-medium underline" href={signInUrl}>{t.signInContinue}</a>}
          {!refused && missing && missing !== 'secretNewHost' && <p className="text-xs text-muted-foreground">{t[missing]}</p>}

          <div className="flex justify-end">
            <Button
              type="submit"
              className="h-auto min-h-10 w-full whitespace-normal py-1.5 text-center sm:min-h-8 sm:w-auto"
              disabled={!canSubmit || !changed || !!missing || save.isPending}
            >
              {save.isPending ? t.saving : t.save}
            </Button>
          </div>
        </fieldset>
      </form>
    </Card>
  );
}

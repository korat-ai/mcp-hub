/**
 * Form for /servers/new — registers a cloud-hosted HTTP MCP server via POST /api/mcp-servers
 * (Increment 1, HTTP MCP direct-to-Space). Mirrors InferenceCreateForms.tsx's ByoEndpointTab
 * structure (closest shape: url + optional auth header name + optional secret) — controlled
 * inputs, inline error mapping via <SecretInput/>, submit → useCreateHttpMcpServer.
 *
 * SECRET DISCIPLINE: `secret` is write-only. It lives only in this component's local state, is
 * rendered through <SecretInput/> (type=password + reveal toggle, autoComplete=new-password),
 * is never included in any URL/query/toast/log, and is cleared from state immediately on a
 * successful submit (component also unmounts on navigate, dropping the state entirely).
 *
 * Increment 2 (HTTP MCP OAuth, Task 6): `authMode` also offers 'oauth' — no static header-name
 * or secret field for it (there is no static secret; the owner authorizes via redirect instead).
 * On a create success carrying `connect.authorizeUrl`, this component passes it to the
 * route so consent can start after the owner and Space are confirmed. On
 * `connect.error` (no authorizeUrl — e.g. the AS doesn't support dynamic client registration),
 * the row still exists (in NeedsReauth) so `onCreated` fires as usual; the owner reconnects from
 * the server detail page (see ServerActions's NeedsReauth branch).
 *
 * "Auto-detect auth mode" feature: on the Remote URL field's onBlur, probes POST
 * /api/mcp-servers/detect-auth and — on a conclusive `none`/`oauth` result — auto-selects the Auth
 * dropdown. A result counts only for the URL still in the field, and never replaces a mode the
 * owner picked. Submit waits for the probe, because a server registered with the wrong mode does
 * not work; an inconclusive result stops that one submit so the owner can pick the mode.
 */
import { useEffect, useLayoutEffect, useRef, useState } from 'react';
import { useMessages } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { Globe, Loader2Icon } from 'lucide-react';
import { Card } from '@/components/ui/card';
import { Button } from '@/components/ui/button';
import { Field, HttpMcpServerFields } from '@/components/domain/HttpMcpServerFields';
import { SecretInput } from '@/components/domain/SecretInput';
import { useCreateHttpMcpServer } from '@/hooks/useCreateHttpMcpServer';
import { api } from '@/lib/api';
import {
  httpMcpServerErrorKey, missingSetting, needsSecret, type HttpMcpServerSettings, type ServerMessageKey,
} from '@/lib/httpMcpServer';
import type { CreateHttpMcpServerRequest, DetectAuthModeResponse } from '@/types/mcpServers';

interface FormState extends HttpMcpServerSettings {
  secret: string;
}

const DEFAULT_FORM: Omit<FormState, 'displayName'> = {
  remoteUrl: '',
  authMode: 'none',
  authHeaderName: '',
  secret: '',
};

function validate(form: FormState): ServerMessageKey | null {
  return missingSetting(form) ?? (needsSecret(form.authMode) && !form.secret.trim() ? 'requiredSecret' : null);
}

/** "Auto-detect auth mode" feature: cheap client-side pre-filter so the probe only ever fires for
 * something that could plausibly be a real MCP endpoint — mirrors SsrfGuard.ValidateUrl's
 * https-only rule (the server rejects anything else with a 400 anyway; this just avoids firing a
 * request that would obviously come back rejected). */
function looksLikeAbsoluteHttpsUrl(value: string): boolean {
  try {
    return new URL(value).protocol === 'https:';
  } catch {
    return false;
  }
}

interface Probe {
  url: string;
  result: Promise<DetectAuthModeResponse['authMode']>;
}

async function probeAuthMode(url: string): Promise<DetectAuthModeResponse['authMode']> {
  try {
    return (await api.mcpServers.detectAuth(url)).authMode;
  } catch {
    return 'unknown';
  }
}

interface Props {
  displayName: string;
  onDisplayNameChange: (value: string) => void;
  suspended?: boolean;
  create: ReturnType<typeof useCreateHttpMcpServer>;
  onCreated: (serverId: string, authorizeUrl?: string) => void;
}

export function McpServerCreateForm({ displayName, onDisplayNameChange, suspended, create, onCreated }: Props) {
  const t = useMessages(serversMessages);
  const [fields, setForm] = useState(DEFAULT_FORM);
  const form: FormState = { displayName, ...fields };
  const [submitError, setSubmitError] = useState<ServerMessageKey | null>(null);

  // "Auto-detect auth mode" feature state — kept separate from FormState since none of it is
  // submitted. `failedUrl` is the URL whose mode the owner was already asked to pick.
  const [detecting, setDetecting] = useState(false);
  const [failedUrl, setFailedUrl] = useState<string | null>(null);
  const probeRef = useRef<Probe | null>(null);
  const modePickedRef = useRef(false);

  // A submit that waits for the probe holds the current number. Editing the form or closing it
  // changes the number, so the wait cannot end in creating something the owner did not submit.
  const [waiting, setWaiting] = useState(false);
  const submitRef = useRef(0);
  useEffect(() => () => { submitRef.current += 1; }, []);
  // Pausing the workspace invalidates a submit that has not yet been sent.
  const [wasSuspended, setWasSuspended] = useState(suspended);
  if (wasSuspended !== suspended) {
    setWasSuspended(suspended);
    if (suspended) setWaiting(false);
  }
  useLayoutEffect(() => {
    if (suspended) submitRef.current += 1;
  }, [suspended]);

  const url = form.remoteUrl.trim();
  const busy = waiting || create.isPending;
  const validationError = validate(form);

  function edit(patch: Partial<Omit<FormState, 'displayName'>>) {
    submitRef.current += 1;
    setWaiting(false);
    setForm((f) => ({ ...f, ...patch }));
  }

  function editSettings({ displayName, ...patch }: Partial<HttpMcpServerSettings>) {
    if (patch.authMode) modePickedRef.current = true;
    edit(patch);
    if (displayName !== undefined) onDisplayNameChange(displayName);
  }

  /** Settles the auth mode for the URL in the field; one URL is probed once. */
  async function detectAuthMode(): Promise<DetectAuthModeResponse['authMode']> {
    if (probeRef.current?.url !== url) {
      probeRef.current = { url, result: probeAuthMode(url) };
      setFailedUrl(null);
      setDetecting(true);
    }
    const probe = probeRef.current;
    const result = await probe.result;
    // A later URL has its own probe; this result says nothing about it.
    if (probeRef.current !== probe) return result;
    setDetecting(false);
    if (!modePickedRef.current) {
      setForm((f) => f.remoteUrl.trim() === url ? { ...f, authMode: result === 'oauth' ? 'oauth' : 'none' } : f);
      setFailedUrl(result === 'unknown' ? url : null);
    }
    return result;
  }

  function handleRemoteUrlBlur() {
    if (!suspended && !modePickedRef.current && looksLikeAbsoluteHttpsUrl(url)) void detectAuthMode();
  }

  async function handleSubmit(e: React.FormEvent) {
    e.preventDefault();
    if (suspended || busy) return;
    setSubmitError(null);
    const err = validate(form);
    if (err) {
      setSubmitError(err);
      return;
    }

    let authMode = form.authMode;
    if (!modePickedRef.current && looksLikeAbsoluteHttpsUrl(url) && failedUrl !== url) {
      const submit = ++submitRef.current;
      setWaiting(true);
      const detected = await detectAuthMode();
      if (submitRef.current !== submit) return;
      setWaiting(false);
      if (detected === 'unknown') return;
      authMode = detected;
    }

    // M4-style trim discipline (mirrors ByokTab/ByoEndpointTab): send trimmed values, only
    // include authHeaderName/secret when the auth mode actually needs them.
    const body: CreateHttpMcpServerRequest = {
      displayName: form.displayName.trim(),
      remoteUrl: url,
      authMode,
      ...(authMode === 'header' ? { authHeaderName: form.authHeaderName.trim() } : {}),
      ...(needsSecret(authMode) ? { secret: form.secret.trim() } : {}),
    };

    create.mutate(body, {
      onSuccess: (created) => {
        setForm(DEFAULT_FORM); // write-only secret: drop it from state immediately
        onDisplayNameChange('');
        create.reset(); // Do not retain mutation variables while the route rechecks the workspace.
        if (created.connect?.authorizeUrl) onCreated(created.id, created.connect.authorizeUrl);
        else onCreated(created.id);
      },
      onError: (err2) => {
        setSubmitError(httpMcpServerErrorKey(err2) ?? 'createFailed');
        create.reset();
      },
    });
  }

  // During a healthy revalidation we can retain field state in memory, but no
  // input is rendered until the same owner and workspace are confirmed again.
  if (suspended) return null;

  return (
    <Card className="p-3 sm:p-5">
      <form onSubmit={handleSubmit} className="flex flex-col gap-4">
        <div className="flex items-center gap-2">
          <Globe className="size-4 shrink-0 text-primary" aria-hidden="true" />
          <h2 className="text-sm font-semibold">{t.createTitle}</h2>
        </div>
        <p className="text-xs text-muted-foreground max-w-xl">
          {t.createDescription}
        </p>

        <HttpMcpServerFields
          settings={form}
          onChange={editSettings}
          onUrlBlur={handleRemoteUrlBlur}
          onUrlInvalid={() => setSubmitError('invalidUrl')}
          // The select stays fully editable while a probe is in flight.
          authStatus={detecting ? (
            <p role="status" className="flex items-center gap-1.5 text-xs text-muted-foreground">
              <Loader2Icon className="size-3 animate-spin" aria-hidden="true" />
              {t.detecting}
            </p>
          ) : failedUrl === url && (
            <p role="status" className="text-xs text-muted-foreground">{t.detectFailed}</p>
          )}
        />

        {needsSecret(form.authMode) && (
          <Field label={t.secret} htmlFor="mcp-http-secret">
            <SecretInput
              id="mcp-http-secret"
              value={form.secret}
              onChange={(v) => edit({ secret: v })}
              placeholder={form.authMode === 'bearer' ? t.bearerValue : t.headerValue}
            />
          </Field>
        )}

        {submitError && (
          <p role="alert" className="text-xs text-destructive">
            {t[submitError]}
          </p>
        )}
        {!submitError && validationError && (
          <p className="text-xs text-muted-foreground">{t[validationError]}</p>
        )}

        <div className="flex justify-end">
          <Button type="submit" className="h-auto min-h-10 w-full whitespace-normal py-1.5 text-center sm:min-h-8 sm:w-auto" disabled={!!validationError || busy}>
            {busy ? t.creating : t.addHttp}
          </Button>
        </div>
      </form>
    </Card>
  );
}

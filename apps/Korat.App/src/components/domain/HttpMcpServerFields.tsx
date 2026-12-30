import type { ReactNode } from 'react';
import { useMessages } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import type { HttpMcpServerSettings } from '@/lib/httpMcpServer';
import type { McpServerAuthMode } from '@/types/mcpServers';

const INPUT_CLASS =
  'w-full rounded-md border border-input bg-background px-3 py-2 text-sm focus:outline-none focus:ring-2 focus:ring-ring disabled:opacity-50';

export function Field({
  label,
  htmlFor,
  hint,
  children,
}: {
  label: string;
  htmlFor: string;
  hint?: string;
  children: ReactNode;
}) {
  return (
    <div className="flex flex-col gap-1.5">
      <label htmlFor={htmlFor} className="text-sm font-medium">
        {label}
      </label>
      {children}
      {hint && <p className="text-xs text-muted-foreground">{hint}</p>}
    </div>
  );
}

export function TextInput(props: React.ComponentProps<'input'>) {
  return <input type="text" autoComplete="off" className={INPUT_CLASS} {...props} />;
}

interface Props {
  settings: HttpMcpServerSettings;
  onChange: (patch: Partial<HttpMcpServerSettings>) => void;
  onUrlBlur?: () => void;
  /** The browser refused the URL. It must not show its own message in the browser's language. */
  onUrlInvalid: () => void;
  authStatus?: ReactNode;
}

/** The fields that adding and editing an HTTP server have in common. */
export function HttpMcpServerFields({ settings, onChange, onUrlBlur, onUrlInvalid, authStatus }: Props) {
  const t = useMessages(serversMessages);
  return (
    <>
      <Field label={t.name} htmlFor="mcp-http-name">
        <TextInput
          id="mcp-http-name"
          value={settings.displayName}
          onChange={(e) => onChange({ displayName: e.target.value })}
          placeholder="my-remote-server"
          maxLength={64}
        />
      </Field>

      <Field label={t.remoteUrl} htmlFor="mcp-http-url" hint={t.remoteUrlHint}>
        <TextInput
          id="mcp-http-url"
          type="url"
          value={settings.remoteUrl}
          onChange={(e) => onChange({ remoteUrl: e.target.value })}
          onBlur={onUrlBlur}
          onInvalid={(event) => {
            event.preventDefault();
            onUrlInvalid();
            event.currentTarget.focus();
          }}
          placeholder="https://example.com/mcp"
        />
      </Field>

      <Field label={t.auth} htmlFor="mcp-http-auth-mode">
        <select
          id="mcp-http-auth-mode"
          value={settings.authMode}
          onChange={(e) => onChange({ authMode: e.target.value as McpServerAuthMode })}
          className={`${INPUT_CLASS} max-sm:px-1`}
        >
          <option value="none">{t.authNone}</option>
          <option value="bearer">{t.authBearer}</option>
          <option value="header">{t.authHeader}</option>
          <option value="oauth">OAuth 2.1</option>
        </select>
        {authStatus}
      </Field>

      {settings.authMode === 'header' && (
        <Field label={t.headerName} htmlFor="mcp-http-header-name">
          <TextInput
            id="mcp-http-header-name"
            value={settings.authHeaderName}
            onChange={(e) => onChange({ authHeaderName: e.target.value })}
            placeholder="X-Api-Key"
          />
        </Field>
      )}
    </>
  );
}

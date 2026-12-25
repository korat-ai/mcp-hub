import { useState } from 'react';
import { Link } from '@tanstack/react-router';
import { Copy } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { Step } from '@/components/domain/McpServerSetupSteps';
import { formatMessage, getLocale, useMessages } from '@/i18n';
import { catalogMessages } from '@/i18n/catalog';
import { toastReceipt } from '@/lib/toast';

function ConfigBlock({ format, content }: { format: 'URL' | 'JSON' | 'TOML'; content: string }) {
  const t = useMessages(catalogMessages);

  async function copy() {
    try {
      await navigator.clipboard.writeText(content);
      toastReceipt('good', catalogMessages[getLocale()].copied, format);
    } catch {
      toastReceipt('bad', catalogMessages[getLocale()].copyFailed, format);
    }
  }

  return (
    <div className="min-w-0 rounded-md border border-border bg-muted/40 px-3 py-2">
      <div className="mb-1 flex justify-end">
        <Button type="button" variant="ghost" size="xs" onClick={copy}>
          <Copy aria-hidden="true" /> {formatMessage(t.copy, { format })}
        </Button>
      </div>
      <pre className="font-mono text-xs whitespace-pre-wrap break-all">{content}</pre>
    </div>
  );
}

type Props = { endpoint: string; spaceId: string; empty: boolean };

export function AgentConnectSteps({ endpoint, spaceId, empty }: Props) {
  const t = useMessages(catalogMessages);
  const [codex, setCodex] = useState(true);
  // A Space-specific key keeps a second connection from replacing the first.
  // Only the stable ID contributes to the TOML key and the example CLI name.
  const name = 'korat_' + spaceId.replace(/[^a-zA-Z0-9_-]/g, '_');
  const toml = `[mcp_servers.${name}]\nurl = ${JSON.stringify(endpoint)}`;
  const config = JSON.stringify({ mcpServers: { korat: { type: 'http', url: endpoint } } }, null, 2);
  return (
    <div className="flex min-w-0 flex-col gap-4">
      <p className="text-sm text-muted-foreground">{t.personalSetupChoice}</p>
      <div role="group" aria-label={t.clientSetup} className="flex flex-wrap gap-2">
        <Button type="button" size="sm" aria-pressed={codex}
          variant={codex ? 'default' : 'outline'} onClick={() => setCodex(true)}>
          Codex
        </Button>
        <Button type="button" size="sm" aria-pressed={!codex}
          variant={codex ? 'outline' : 'default'} onClick={() => setCodex(false)}>
          {t.otherClients}
        </Button>
      </div>
      <ol className="flex flex-col gap-4 text-xs text-muted-foreground">
        {codex ? (
          <Step n={1} title={t.addToCodex}>
            <p>
              {t.addToCodexInstruction}
            </p>
            <ConfigBlock format="URL" content={endpoint} />
            <details>
              <summary className="cursor-pointer font-medium text-foreground">{t.tomlOption}</summary>
              <p className="my-2">
                {t.tomlBeforeFile}{' '}<code>config.toml</code>{t.tomlAfterFile}
              </p>
              <ConfigBlock format="TOML" content={toml} />
              <p className="mt-2 break-all">
                {t.tomlSignIn}{' '}<code>codex mcp login {name}</code>.
              </p>
            </details>
          </Step>
        ) : (
          <Step n={1} title={t.addRemote}>
            <p>{t.addRemoteInstruction}</p>
            <ConfigBlock format="JSON" content={config} />
          </Step>
        )}
        <Step n={2} title={t.signInKorat}>
          <p>
            {t.signInInstruction}
          </p>
          <Link to="/connected-apps" className="underline">{t.reviewApps}</Link>
        </Step>
        <Step n={3} title={t.verifyTool}>
          {empty ? (
            <p>{t.noServers}</p>
          ) : (
            <p>
              {t.requestAccessBefore}{' '}<code>request-access__&lt;server&gt;</code>{t.requestAccessAfter}
            </p>
          )}
          <div className="flex flex-wrap gap-x-4 gap-y-1">
            <Link to="/" className="underline">{t.pendingRequests}</Link>
            <Link to="/grants" className="underline">{t.reviewPermissions}</Link>
          </div>
        </Step>
      </ol>
    </div>
  );
}

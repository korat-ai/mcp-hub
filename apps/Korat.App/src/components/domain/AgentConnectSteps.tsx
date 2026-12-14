import { useState } from 'react';
import { Link } from '@tanstack/react-router';
import { Copy } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { Step } from '@/components/domain/McpServerSetupSteps';
import { toastReceipt } from '@/lib/toast';

function ConfigBlock({ label, content }: { label: string; content: string }) {
  async function copy() {
    try {
      await navigator.clipboard.writeText(content);
      toastReceipt('good', 'Copied', label);
    } catch {
      toastReceipt('bad', 'Could not copy', label);
    }
  }

  return (
    <div className="min-w-0 rounded-md border border-border bg-muted/40 px-3 py-2">
      <div className="mb-1 flex justify-end">
        <Button type="button" variant="ghost" size="xs" onClick={copy}>
          <Copy /> Copy {label}
        </Button>
      </div>
      <pre className="font-mono text-xs whitespace-pre-wrap break-all">{content}</pre>
    </div>
  );
}

type Props = { endpoint: string; spaceId: string; empty: boolean };

export function AgentConnectSteps({ endpoint, spaceId, empty }: Props) {
  const [codex, setCodex] = useState(true);
  // A Space-specific key keeps a second connection from replacing the first.
  // Only the stable ID contributes to the TOML key and the example CLI name.
  const name = 'korat_' + spaceId.replace(/[^a-zA-Z0-9_-]/g, '_');
  const toml = `[mcp_servers.${name}]\nurl = ${JSON.stringify(endpoint)}`;
  const config = JSON.stringify({ mcpServers: { korat: { type: 'http', url: endpoint } } }, null, 2);
  return (
    <div className="flex min-w-0 flex-col gap-4">
      <div role="group" aria-label="Client setup" className="flex flex-wrap gap-2">
        <Button type="button" size="sm" aria-pressed={codex}
          variant={codex ? 'default' : 'outline'} onClick={() => setCodex(true)}>
          Codex
        </Button>
        <Button type="button" size="sm" aria-pressed={!codex}
          variant={codex ? 'outline' : 'default'} onClick={() => setCodex(false)}>
          Other MCP clients
        </Button>
      </div>
      <ol className="flex flex-col gap-4 text-xs text-muted-foreground">
        {codex ? (
          <Step n={1} title="Add this Space to Codex">
            <p>
              In MCP settings, add a Streamable HTTP server with this URL.
              Choose a new name for each Space.
            </p>
            <ConfigBlock label="URL" content={endpoint} />
            <details>
              <summary className="cursor-pointer font-medium text-foreground">Configure with TOML instead</summary>
              <p className="my-2">
                Add this entry once to your Codex <code>config.toml</code>. Save and
                reload the client.
              </p>
              <ConfigBlock label="TOML" content={toml} />
              <p className="mt-2 break-all">
                For this entry, start sign-in with <code>codex mcp login {name}</code>.
              </p>
            </details>
          </Step>
        ) : (
          <Step n={1} title="Add a remote MCP server">
            <p>Use Streamable HTTP with OAuth. For clients that accept JSON, use this example.</p>
            <ConfigBlock label="JSON" content={config} />
          </Step>
        )}
        <Step n={2} title="Sign in to Korat">
          <p>
            Start OAuth in your client. In the browser, check the Space and approve the
            connection. Server access requires a separate permission.
          </p>
          <Link to="/connected-apps" className="underline">Review or disconnect apps</Link>
        </Step>
        <Step n={3} title="Get permission and verify a tool">
          {empty ? (
            <p>This Space has no servers yet. Add a server before trying its tools.</p>
          ) : (
            <p>
              Use <code>request-access__&lt;server&gt;</code> when offered.
              After approval, try a known read-only tool and check the result.
            </p>
          )}
          <div className="flex flex-wrap gap-x-4 gap-y-1">
            <Link to="/" className="underline">Pending requests</Link>
            <Link to="/grants" className="underline">Review or revoke permissions</Link>
          </div>
        </Step>
      </ol>
    </div>
  );
}

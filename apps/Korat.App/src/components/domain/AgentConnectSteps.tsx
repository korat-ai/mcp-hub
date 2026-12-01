import { useCallback } from 'react';
import { Copy } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { Step } from '@/components/domain/McpServerSetupSteps';
import { toastReceipt } from '@/lib/toast';

function JsonBlock({ content }: { content: string }) {
  const copy = useCallback(async () => {
    try {
      await navigator.clipboard.writeText(content);
      toastReceipt('good', 'Copied', 'config');
    } catch {
      toastReceipt('bad', 'Could not copy', 'config');
    }
  }, [content]);

  return (
    <div className="min-w-0 rounded-md border border-border bg-muted/40 px-3 py-2">
      <div className="mb-1 flex justify-end">
        <Button
          type="button"
          variant="ghost"
          size="xs"
          onClick={copy}
        >
          <Copy />
          Copy config
        </Button>
      </div>
      <pre className="overflow-x-auto font-mono text-xs whitespace-pre">{content}</pre>
    </div>
  );
}

/**
 * Presentational list of steps for connecting an MCP client to the whole Space.
 * Used by the "Connect an MCP client to your Space" modal on the Servers page.
 */
export function AgentConnectSteps({ endpoint }: { endpoint: string }) {
  const config = JSON.stringify({ mcpServers: { korat: { type: 'http', url: endpoint } } }, null, 2);
  return (
    <ol className="flex flex-col gap-4">
      <Step n={1} title="Add the Space as a remote MCP server">
        <p className="text-xs text-muted-foreground">Use Streamable HTTP and sign in with OAuth when prompted. If your client accepts this JSON format, use:</p>
        <JsonBlock content={config} />
        <p className="text-xs text-muted-foreground">
          Clients that only support local stdio cannot connect directly. No Korat CLI is
          required on the consuming machine.
        </p>
      </Step>

      <Step n={2} title="Permitted servers appear automatically">
        <p className="text-xs text-muted-foreground">
          Each permitted server shows up as{' '}
          <code className="font-mono">&lt;server&gt;__&lt;tool&gt;</code>. Newly approved servers
          appear without a restart — no reconfig needed.
        </p>
      </Step>

      <Step n={3} title="Request access to more">
        <p className="text-xs text-muted-foreground">
          For a server this consumer is not yet permitted to use, call the{' '}
          <code className="font-mono">request-access__&lt;server&gt;</code> tool. The Space owner
          approves it here in the console, and its tools appear automatically.
        </p>
      </Step>
    </ol>
  );
}

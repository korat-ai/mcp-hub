import { Link } from '@tanstack/react-router';
import { Cable, Copy } from 'lucide-react';
import { Card, CardContent, CardHeader, CardTitle, CardDescription } from '@/components/ui/card';
import { Button } from '@/components/ui/button';
import { toastReceipt } from '@/lib/toast';

/**
 * Compact instructional card shown on the Servers page, including an empty Space. Teaches users how to connect an MCP client to the whole Space in one
 * Streamable HTTP endpoint.
 */
export function AgentConnectCard({ endpoint }: { endpoint: string }) {
  async function copyEndpoint() {
    try {
      await navigator.clipboard.writeText(endpoint);
      toastReceipt('good', 'Copied', 'MCP endpoint');
    } catch {
      toastReceipt('bad', 'Could not copy', 'MCP endpoint');
    }
  }

  return (
    <Card size="sm">
      <CardHeader>
        <div className="flex items-center gap-2">
          <Cable className="size-4 text-muted-foreground shrink-0" />
          <CardTitle>Connect an MCP client to this Space</CardTitle>
        </div>
        <CardDescription>
          Point any MCP client at your whole Space. Every permitted server shows up behind one
          endpoint — new servers and approvals appear automatically, no reconfig.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-2">
        <div className="flex items-center gap-2 rounded-md border border-border bg-muted/40 px-3 py-2">
          <code className="min-w-0 flex-1 break-all text-xs">{endpoint}</code>
          <Button type="button" variant="ghost" size="xs" className="shrink-0" aria-label="Copy MCP endpoint"
            onClick={() => { void copyEndpoint(); }}>
            <Copy />
            Copy URL
          </Button>
        </div>
        <div className="flex justify-end">
          <Link
            to="/servers/how_to_connect"
            className="text-xs text-muted-foreground hover:text-foreground transition-colors"
          >
            Details →
          </Link>
        </div>
      </CardContent>
    </Card>
  );
}

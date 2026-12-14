import { Link } from '@tanstack/react-router';
import { formatMessage, getLocale, useLocale } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { catalogMessages } from '@/i18n/catalog';
import { Cable, Copy } from 'lucide-react';
import { Card, CardContent, CardHeader, CardTitle, CardDescription } from '@/components/ui/card';
import { Button } from '@/components/ui/button';
import { toastReceipt } from '@/lib/toast';

/**
 * Compact instructional card shown on the Servers page, including an empty Space. Teaches users how to connect an MCP client to the whole Space in one
 * Streamable HTTP endpoint.
 */
export function AgentConnectCard({ endpoint }: { endpoint: string }) {
  const locale = useLocale();
  const t = serversMessages[locale];
  const catalog = catalogMessages[locale];
  async function copyEndpoint() {
    try {
      await navigator.clipboard.writeText(endpoint);
      const current = getLocale();
      toastReceipt('good', catalogMessages[current].copied, serversMessages[current].endpoint);
    } catch {
      const current = getLocale();
      toastReceipt('bad', catalogMessages[current].copyFailed, serversMessages[current].endpoint);
    }
  }

  return (
    <Card size="sm">
      <CardHeader>
        <div className="flex items-center gap-2">
          <Cable aria-hidden="true" className="size-4 text-muted-foreground shrink-0" />
          <CardTitle>{t.connectCardTitle}</CardTitle>
        </div>
        <CardDescription>
          {t.connectCardDescription}
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-2">
        <div className="flex items-center gap-2 rounded-md border border-border bg-muted/40 px-3 py-2">
          <code className="min-w-0 flex-1 break-all text-xs">{endpoint}</code>
          <Button type="button" variant="ghost" size="xs" className="shrink-0" aria-label={t.copyEndpoint}
            onClick={() => { void copyEndpoint(); }}>
            <Copy aria-hidden="true" />
            {formatMessage(catalog.copy, { format: 'URL' })}
          </Button>
        </div>
        <div className="flex justify-end">
          <Link
            to="/servers/how_to_connect"
            className="text-xs text-muted-foreground hover:text-foreground transition-colors"
          >
            {t.connectDetails}
          </Link>
        </div>
      </CardContent>
    </Card>
  );
}

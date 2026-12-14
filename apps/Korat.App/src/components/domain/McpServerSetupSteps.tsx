import { type ReactNode } from 'react';
import { useMessages } from '@/i18n';
import { onboardingMessages } from '@/i18n/onboarding';
import { CommandLine } from '@/components/domain/CommandLine';

export { CommandLine };

export function Step({ n, title, children }: { n: number; title: string; children: ReactNode }) {
  return (
    <li className="flex gap-3">
      <span className="flex size-6 shrink-0 items-center justify-center rounded-full bg-primary/10 text-xs font-semibold tabular-nums text-primary">
        {n}
      </span>
      <div className="min-w-0 flex-1 space-y-1.5 wrap-anywhere">
        <div className="text-sm font-medium">{title}</div>
        {children}
      </div>
    </li>
  );
}

/**
 * Presentational list of MCP-server publishing steps.
 * Used by the "Add MCP server" modal on the Servers page.
 */
export function McpServerSetupSteps() {
  const t = useMessages(onboardingMessages);
  const serviceInstall = 'korat service install';
  const mcpAdd = 'korat mcp add <name> --command "..."';
  const mcpList = 'korat mcp list';

  return (
    <ol className="flex flex-col gap-4">
      <Step n={1} title={t.ensureRuntime}>
        <CommandLine command={serviceInstall} />
        <p className="text-xs text-muted-foreground">
          {t.ensureRuntimeHint}{' '}
          <code className="font-mono">korat service status</code>.
        </p>
      </Step>

      <Step n={2} title={t.publishServer}>
        <CommandLine command={mcpAdd} />
        <p className="text-xs text-muted-foreground">
          {t.replaceName}{' '}<code className="font-mono">&lt;name&gt;</code>{' '}{t.shortIdentifier}{' '}
          <code className="font-mono">--command</code>{' '}{t.startCommand}{' '}
          <code className="font-mono">npx -y @modelcontextprotocol/server-filesystem ~/docs</code>{t.publishAfterExample}
        </p>
      </Step>

      <Step n={3} title={t.verifyLive}>
        <CommandLine command={mcpList} />
        <p className="text-xs text-muted-foreground">
          {t.statusShownLocal}<span aria-hidden>💻</span>{t.statusShownCloud}<span aria-hidden>☁️</span>{t.statusExpected}{' '}
          <code className="font-mono">💻:✅ ☁️:✅</code>{t.statusOk}{' '}
          <code className="font-mono">💻:⏸</code>{' '}{t.statusPaused}{' '}
          <code className="font-mono">☁️:💤</code>{' '}{t.statusOffline}
        </p>
      </Step>
    </ol>
  );
}

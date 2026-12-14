import { useCallback, useState, type ReactNode } from 'react';
import { Copy } from 'lucide-react';
import { HubCliDownloads } from '@/components/domain/HubCliDownloads';
import { Button } from '@/components/ui/button';
import { toastReceipt } from '@/lib/toast';
import { cn } from '@/lib/utils';

function CommandLine({ command }: { command: string }) {
  const copy = useCallback(() => {
    void navigator.clipboard?.writeText(command);
    toastReceipt('good', 'Copied', 'command');
  }, [command]);

  return (
    <div className="flex items-center gap-2 rounded-md border border-border bg-muted/40 px-3 py-2 font-mono text-xs">
      <span aria-hidden className="select-none text-muted-foreground">$</span>
      <code className="min-w-0 flex-1 overflow-x-auto whitespace-pre">{command}</code>
      <Button type="button" variant="ghost" size="icon-xs" aria-label="Copy command" onClick={copy}>
        <Copy />
      </Button>
    </div>
  );
}

function Step({ n, title, children }: { n: number; title: string; children: ReactNode }) {
  return (
    <li className="flex gap-3">
      <span className="flex size-6 shrink-0 items-center justify-center rounded-full bg-primary/10 text-xs font-semibold tabular-nums text-primary">
        {n}
      </span>
      <div className="min-w-0 flex-1 space-y-1.5">
        <div className="text-sm font-medium">{title}</div>
        {children}
      </div>
    </li>
  );
}

type OsTab = 'macos' | 'linux' | 'windows';

const OS_TABS: { id: OsTab; label: string }[] = [
  { id: 'macos', label: 'macOS' },
  { id: 'linux', label: 'Linux' },
  { id: 'windows', label: 'Windows' },
];

function OsTabs({ value, onChange }: { value: OsTab; onChange: (v: OsTab) => void }) {
  return (
    <div className="flex gap-1 rounded-md border border-border bg-muted/30 p-0.5 w-fit">
      {OS_TABS.map(({ id, label }) => (
        <button
          key={id}
          type="button"
          onClick={() => onChange(id)}
          className={cn(
            'rounded px-2.5 py-1 text-xs font-medium transition-colors',
            value === id
              ? 'bg-background text-foreground shadow-sm'
              : 'text-muted-foreground hover:text-foreground',
          )}
          aria-pressed={value === id}
        >
          {label}
        </button>
      ))}
    </div>
  );
}

// Match LoginCommand's default Hub. The two hosted consoles use the public CLI's default issuer.
const DEFAULT_CLOUD = 'https://my.korat.ai';
const HOSTED_DEV_CLOUD = 'https://my.korat.dev';

function SelfHostedSignIn({ origin }: { origin: string }) {
  return (
    <>
      <p className="text-xs text-muted-foreground">
        Ask your Hub administrator for the sign-in provider URL. Set <code>--issuer</code> to that URL
        and <code>--cloud</code> to this Hub’s URL, <code className="break-all">{origin}</code>.
      </p>
      <code className="block select-none rounded-md border border-border bg-muted/40 px-3 py-2 text-xs wrap-anywhere">
        {'korat login --cloud <hub-url> --issuer <sign-in-provider-url>'}
      </code>
    </>
  );
}

function HostedInstallInstructions() {
  const [os, setOs] = useState<OsTab>('macos');
  const installUnix = 'curl -fsSL https://get.korat.ai/install.sh | sh';
  const installWindows = 'irm https://get.korat.ai/install.ps1 | iex';

  return (
    <div className="space-y-1.5">
      <OsTabs value={os} onChange={setOs} />
      {os !== 'windows' && <CommandLine command={installUnix} />}
      {os === 'macos' && (
        <p className="text-xs text-muted-foreground">
          Or with Homebrew:{' '}
          <code className="font-mono">brew install korat-ai/tap/korat</code>
        </p>
      )}
      {os === 'windows' && (
        <>
          <CommandLine command={installWindows} />
          <p className="text-xs text-primary/90">
            <span className="font-semibold">Windows CLI is alpha.</span> The native background
            service (Scheduled Task) and MCP spawning are built but still under active testing —
            expect rough edges and please report issues.
          </p>
        </>
      )}
    </div>
  );
}

export function NodeSetupSteps({ cloudOrigin }: { cloudOrigin: string }) {
  const origin = cloudOrigin.replace(/\/+$/, '');
  const hosted = origin === DEFAULT_CLOUD || origin === HOSTED_DEV_CLOUD;
  const serviceInstall = 'korat service install';
  const mcpAdd = 'korat mcp add <name> --command "..."';

  return (
    <ol className="flex min-w-0 flex-col gap-4">
      <Step n={1} title="Install the CLI">
        {hosted && <HostedInstallInstructions />}
        <HubCliDownloads hosted={hosted} />
      </Step>

      <Step n={2} title="Sign in (device-flow OAuth)">
        {hosted
          ? <CommandLine command={origin === DEFAULT_CLOUD ? 'korat login' : `korat login --cloud ${HOSTED_DEV_CLOUD}`} />
          : <SelfHostedSignIn origin={origin} />}
        <p className="text-xs text-muted-foreground">
          Approve this device in your browser. The token is saved to{' '}
          <code className="font-mono">~/.korat/credentials</code>.
        </p>
      </Step>

      <Step n={3} title="Start the background service">
        <CommandLine command={serviceInstall} />
        <p className="text-xs text-muted-foreground">
          Installs and starts an always-on publisher runtime (launchd on macOS, systemd --user on
          Linux, a per-user Scheduled Task on Windows) that auto-starts at login. Check status with{' '}
          <code className="font-mono">korat service status</code>.
        </p>
      </Step>

      <Step n={4} title="Publish an MCP server">
        <CommandLine command={mcpAdd} />
        <p className="text-xs text-muted-foreground">
          Registers the server locally; the running service serves it automatically. Add
          as many servers as you like — they all stay online without manual restarts.
        </p>
      </Step>
    </ol>
  );
}

import { useState } from 'react';
import { useMessages } from '@/i18n';
import { onboardingMessages } from '@/i18n/onboarding';
import { HubCliDownloads } from '@/components/domain/HubCliDownloads';
import { HubSdkDownloads } from '@/components/domain/HubSdkDownloads';
import { sdkDownloadMessages } from '@/i18n/sdkDownloads';
import { Button } from '@/components/ui/button';
import { CommandLine, Step } from '@/components/domain/McpServerSetupSteps';
import { cn } from '@/lib/utils';

type OsTab = 'macos' | 'linux' | 'windows';

const OS_TABS: { id: OsTab; label: string }[] = [
  { id: 'macos', label: 'macOS' },
  { id: 'linux', label: 'Linux' },
  { id: 'windows', label: 'Windows' },
];

function OsTabs({ value, onChange }: { value: OsTab; onChange: (v: OsTab) => void }) {
  const t = useMessages(onboardingMessages);
  return (
    <div role="group" aria-label={t.osOptions} className="flex gap-1 rounded-md border border-border bg-muted/30 p-0.5 w-fit">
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
  const t = useMessages(onboardingMessages);
  return (
    <>
      <p className="text-xs text-muted-foreground">
        {t.selfHostedBefore}{' '}<code>--issuer</code>{' '}{t.selfHostedBetween}{' '}
        <code>--cloud</code>{' '}{t.selfHostedAfter}{' '}<code className="break-all">{origin}</code>.
      </p>
      <code className="block select-none rounded-md border border-border bg-muted/40 px-3 py-2 text-xs wrap-anywhere">
        {'korat login --cloud <hub-url> --issuer <sign-in-provider-url>'}
      </code>
    </>
  );
}

function HostedInstallInstructions() {
  const t = useMessages(onboardingMessages);
  const [os, setOs] = useState<OsTab>('macos');
  const installUnix = 'curl -fsSL https://get.korat.ai/install.sh | sh';
  const installWindows = 'irm https://get.korat.ai/install.ps1 | iex';

  return (
    <div className="space-y-1.5">
      <OsTabs value={os} onChange={setOs} />
      {os !== 'windows' && <CommandLine command={installUnix} />}
      {os === 'macos' && (
        <p className="text-xs text-muted-foreground">
          {t.hostedHomebrew}{' '}
          <code className="font-mono">brew install korat-ai/tap/korat</code>
        </p>
      )}
      {os === 'windows' && (
        <>
          <CommandLine command={installWindows} />
          <p className="text-xs text-primary/90">
            <span className="font-semibold">{t.windowsAlpha}</span> {t.windowsAlphaHint}
          </p>
        </>
      )}
    </div>
  );
}

export function NodeSetupSteps({ cloudOrigin }: { cloudOrigin: string }) {
  const t = useMessages(sdkDownloadMessages);
  const [method, setMethod] = useState<'cli' | 'sdk'>('cli');

  return (
    <div className="min-w-0 space-y-4">
      <div role="group" aria-label={t.setupMethod} className="grid grid-cols-[auto_minmax(0,1fr)] items-stretch gap-2 sm:flex sm:flex-wrap">
        <Button type="button" aria-pressed={method === 'cli'} variant={method === 'cli' ? 'default' : 'outline'} className="h-auto min-h-8" onClick={() => setMethod('cli')}>
          {t.cli}
        </Button>
        <Button type="button" aria-pressed={method === 'sdk'} variant={method === 'sdk' ? 'default' : 'outline'} className="max-w-full h-auto min-h-8 whitespace-normal" onClick={() => setMethod('sdk')}>
          {t.sdk}
        </Button>
      </div>
      {method === 'cli' ? <CliSetupSteps cloudOrigin={cloudOrigin} /> : <HubSdkDownloads />}
    </div>
  );
}

function CliSetupSteps({ cloudOrigin }: { cloudOrigin: string }) {
  const t = useMessages(onboardingMessages);
  const origin = cloudOrigin.replace(/\/+$/, '');
  const hosted = origin === DEFAULT_CLOUD || origin === HOSTED_DEV_CLOUD;
  const serviceInstall = 'korat service install';
  const mcpAdd = 'korat mcp add <name> --command "..."';

  return (
    <ol className="flex min-w-0 flex-col gap-4">
      <Step n={1} title={t.installCli}>
        {hosted && <HostedInstallInstructions />}
        <HubCliDownloads hosted={hosted} />
      </Step>

      <Step n={2} title={t.deviceSignIn}>
        {hosted
          ? <CommandLine command={origin === DEFAULT_CLOUD ? 'korat login' : `korat login --cloud ${HOSTED_DEV_CLOUD}`} />
          : <SelfHostedSignIn origin={origin} />}
        <p className="text-xs text-muted-foreground">
          {t.approveDevice}{' '}
          <code className="font-mono">~/.korat/credentials</code>.
        </p>
      </Step>

      <Step n={3} title={t.startService}>
        <CommandLine command={serviceInstall} />
        <p className="text-xs text-muted-foreground">
          {t.startServiceHint}{' '}
          <code className="font-mono">korat service status</code>.
        </p>
      </Step>

      <Step n={4} title={t.publishServer}>
        <CommandLine command={mcpAdd} />
        <p className="text-xs text-muted-foreground">
          {t.publishHint}
        </p>
      </Step>
    </ol>
  );
}

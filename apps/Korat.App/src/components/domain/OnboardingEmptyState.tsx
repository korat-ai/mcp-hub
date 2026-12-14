import { Terminal } from 'lucide-react';
import { useMessages } from '@/i18n';
import { onboardingMessages } from '@/i18n/onboarding';
import { Card } from '@/components/ui/card';
import { NodeSetupSteps } from '@/components/domain/NodeSetupSteps';

/**
 * Shown on the Overview when the Space is brand-new (no publisher runtimes, no MCP servers, no
 * pending requests). Replaces the premature "No pending access requests" empty state
 * with the concrete next step: install the CLI, sign in, bring a runtime online.
 *
 * `cloudOrigin` identifies the current Hub in the CLI sign-in instructions.
 */
export function OnboardingEmptyState({ cloudOrigin }: { cloudOrigin: string }) {
  const t = useMessages(onboardingMessages);
  return (
    <Card className="min-w-0 p-4 sm:p-6 md:p-8">
      <div className="flex items-center gap-2 text-primary">
        <Terminal aria-hidden="true" className="size-5" />
        <h2 className="text-base font-semibold">{t.firstRuntime}</h2>
      </div>
      <p className="mt-1.5 max-w-prose text-sm text-muted-foreground">
        {t.firstRuntimeHint}
      </p>

      <div className="mt-5 min-w-0">
        <NodeSetupSteps cloudOrigin={cloudOrigin} />
      </div>
    </Card>
  );
}

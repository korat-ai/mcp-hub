import { Terminal } from 'lucide-react';
import type { ReactNode } from 'react';
import { useMessages } from '@/i18n';
import { onboardingMessages } from '@/i18n/onboarding';
import { overviewMessages } from '@/i18n/overview';
import { NodeSetupSteps } from '@/components/domain/NodeSetupSteps';

/** First-run experience with a catalog entry point and the existing local setup instructions.
 * The overview provides the catalog action in its router context. */
export function OnboardingEmptyState({ cloudOrigin, catalogAction }: { cloudOrigin: string; catalogAction?: ReactNode }) {
  const t = useMessages(onboardingMessages);
  const v = useMessages(overviewMessages);
  return (
    <div className="overview-onboarding">
      {catalogAction && (
        <div className="overview-start">
          <h1>{v.startFirst}</h1>
          <p>{v.startFirstHint}</p>
          {catalogAction}
        </div>
      )}
      <section className="overview-runtime">
        <div className="flex items-center gap-2">
          <Terminal aria-hidden="true" className="size-5" />
          <h2>{t.firstRuntime}</h2>
        </div>
        <p className="mt-1.5 max-w-prose text-sm text-muted-foreground">
          {t.firstRuntimeHint}
        </p>
        <div className="mt-5 min-w-0">
          <NodeSetupSteps cloudOrigin={cloudOrigin} />
        </div>
      </section>
    </div>
  );
}

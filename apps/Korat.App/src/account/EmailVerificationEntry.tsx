import { useEffect, useState, type ReactNode } from 'react';
import { onlineManager } from '@tanstack/react-query';
import { useMessages } from '@/i18n';
import { securityMessages } from '@/i18n/security';

export function VerificationAddress() {
  useEffect(() => {
    if (typeof window !== 'undefined' && window.location.search.includes('token=')) {
      const { pathname, hash } = window.location;
      window.history.replaceState(window.history.state, '', pathname + hash);
    }
  }, []);
  return <meta name="referrer" content="no-referrer" />;
}

// A confirmation link opened offline needs a new visit from the original
// email. Never mount the workspace or schedule a write for this visit.
export function EmailVerificationEntry({ children }: { children: ReactNode }) {
  const [startedOffline] = useState(() => !onlineManager.isOnline() || navigator.onLine === false);
  return startedOffline ? <OfflineNotice /> : children;
}

function OfflineNotice() {
  const t = useMessages(securityMessages);
  return (
    <main className="signin-main">
      <VerificationAddress />
      <div className="signin-result space-y-5" role="alert">
        <h1>{t.verifyFailedTitle}</h1>
        <p>{t.verifyOffline}</p>
        <a className="underline" href="/app/account/security">{t.requestNewEmailChange}</a>
      </div>
    </main>
  );
}

import { Button } from '@/components/ui/button';
import { Card, CardContent } from '@/components/ui/card';
import { useMessages } from '@/i18n';
import { sharingMessages } from '@/i18n/sharing';

const RETURN_URL = encodeURIComponent('/app/account/sharing');

export function SharingSignIn({ workAccount, message }: { workAccount: boolean; message?: string }) {
  const t = useMessages(sharingMessages);
  return (
    <Card>
      <CardContent className="space-y-3">
        <p role="status">{message ?? (workAccount ? t.signInForManagement : t.signInForSharing)}</p>
        <Button asChild className="h-auto min-h-10 max-w-full whitespace-normal">
          {workAccount ? (
            <a href={`/signin/korat?returnUrl=${RETURN_URL}`}>{t.continueSso}</a>
          ) : <a href={`/app/signin?returnUrl=${RETURN_URL}`}>{t.signIn}</a>}
        </Button>
      </CardContent>
    </Card>
  );
}

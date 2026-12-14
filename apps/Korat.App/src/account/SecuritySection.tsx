/**
 * SecuritySection — compose EmailChangeForm and SessionsList.
 *
 * Receives pre-fetched `me` data from the parent (AccountLayout or test
 * harness) so it renders synchronously without its own me-query.
 */
import { useMessages } from '@/i18n';
import { securityMessages } from '@/i18n/security';
import type { MeDto } from '@/types/api';
import { EmailChangeForm } from '@/account/EmailChangeForm';
import { SessionsList } from '@/account/SessionsList';
import {
  Card,
  CardContent,
  CardHeader,
  CardTitle,
} from '@/components/ui/card';

interface Props {
  me: MeDto;
  checkingAccount?: boolean;
}

export function SecuritySection({ me, checkingAccount = false }: Props) {
  const t = useMessages(securityMessages);
  return (
    <div className="space-y-6">
      <Card>
        <CardHeader>
          <CardTitle>{t.changeEmail}</CardTitle>
        </CardHeader>
        <CardContent>
          <EmailChangeForm me={me} />
        </CardContent>
      </Card>

      <Card>
        <CardHeader>
          <CardTitle>{t.activeSessions}</CardTitle>
        </CardHeader>
        <CardContent>
          {!checkingAccount && <SessionsList accountId={me.userId} />}
        </CardContent>
      </Card>
    </div>
  );
}

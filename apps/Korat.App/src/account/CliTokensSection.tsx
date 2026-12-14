/**
 * CliTokensSection — card wrapper that composes CliTokenList.
 *
 * Placed at /account/cli route. Reads token data for the verified account.
 */
import { useMessages } from '@/i18n';
import { cliMessages } from '@/i18n/cli';
import { CliTokenList } from '@/account/CliTokenList';
import {
  Card,
  CardContent,
  CardHeader,
  CardTitle,
} from '@/components/ui/card';

export function CliTokensSection({ accountId }: { accountId: string }) {
  const t = useMessages(cliMessages);
  return (
    <Card>
      <CardHeader>
        <CardTitle>{t.tokens}</CardTitle>
      </CardHeader>
      <CardContent>
        <CliTokenList accountId={accountId} />
      </CardContent>
    </Card>
  );
}

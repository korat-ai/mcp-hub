/**
 * CliTokensSection — card wrapper that composes CliTokenList.
 *
 * Placed at /account/cli route. No props — reads data through hooks.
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

export function CliTokensSection() {
  const t = useMessages(cliMessages);
  return (
    <Card>
      <CardHeader>
        <CardTitle>{t.tokens}</CardTitle>
      </CardHeader>
      <CardContent>
        <CliTokenList />
      </CardContent>
    </Card>
  );
}

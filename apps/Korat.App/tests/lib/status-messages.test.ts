import { describe, expect, it } from 'vitest';
import { locales } from '@/i18n';
import { statusMessages } from '@/i18n/status';

// `korat service` subcommands an owner can run (apps/Korat.Cli/Commands/ServiceCommand.cs).
// `run` is the daemon entry point started by the OS unit, so it is not advice for a person.
const ownerSubcommands = ['install', 'uninstall', 'reinstall', 'status'];

describe('status hints', () => {
  it.each(locales)('only name service commands that the CLI has in %s', (locale) => {
    const commands = Object.values(statusMessages[locale])
      .flatMap(text => [...text.matchAll(/korat service (\w+)/g)].map(match => match[1]));
    expect(commands).toHaveLength(3);
    expect(ownerSubcommands).toEqual(expect.arrayContaining(commands));
  });
});

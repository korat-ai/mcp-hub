import { useId, useState } from 'react';
import { Button } from '@/components/ui/button';
import { formatMessage, useLocale, useMessages } from '@/i18n';
import { employeeAccessMessages } from '@/i18n/employeeAccess';
import type { DirectoryMembershipEntry, DirectoryMembershipPage, EmployeeAccessDto } from '@/types/api';

export function EmployeeDirectoryMembership({ details, pages, loadMore, more, disabled }: {
  details: EmployeeAccessDto;
  pages: DirectoryMembershipPage[];
  loadMore: () => void;
  more: boolean;
  disabled: boolean;
}) {
  const t = useMessages(employeeAccessMessages);
  const locale = useLocale();
  const id = useId();
  const [showIds, setShowIds] = useState(false);
  if (details.directoryState !== 'current') return null;
  const first = details.directoryMembership;
  if (!first) return <p className="break-words text-muted-foreground">{t.membershipUnknown}</p>;
  const allPages = [first, ...pages];
  const departments = allPages.flatMap(page => page.departments);
  const groups = allPages.flatMap(page => page.groups);
  const date = new Intl.DateTimeFormat(locale, { dateStyle: 'medium', timeStyle: 'medium', timeZone: 'UTC' });
  const scrollClass = 'max-h-56 min-w-0 overflow-y-auto rounded-md border border-border p-2.5 focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-ring';
  const renderEntry = ({ id, name }: DirectoryMembershipEntry) => (
    <li key={id} className="min-w-0 break-words">
      {name ? <bdi className="block font-medium wrap-anywhere">{name}</bdi>
        : <span className="block text-muted-foreground">{t.membershipNameUnknown}</span>}
      {(!name || showIds) && <span className="block text-xs text-muted-foreground">
        {t.membershipId} <code dir="ltr" className="break-all">{id}</code>
      </span>}
    </li>
  );
  return (
    <section className="min-w-0 space-y-3 border-t border-border pt-3" aria-label={t.directoryMembership}>
      <div className="flex flex-wrap items-center justify-between gap-x-3">
        <h5 className="font-semibold">{t.directoryMembership}</h5>
        {(departments.some(d => d.name) || groups.some(g => g.name)) && (
          <label className="flex min-h-9 cursor-pointer items-center gap-2 text-xs">
            <input type="checkbox" checked={showIds} onChange={event => setShowIds(event.target.checked)} />
            {t.showIds}
          </label>
        )}
      </div>
      <dl className="grid gap-2 text-xs text-muted-foreground sm:grid-cols-2 sm:gap-4">
        <div><dt>{t.observedAt}</dt><dd><time dateTime={first.observedAt}>{date.format(Date.parse(first.observedAt))} UTC</time></dd></div>
        <div><dt>{t.validUntil}</dt><dd><time dateTime={first.validUntil}>{date.format(Date.parse(first.validUntil))} UTC</time></dd></div>
      </dl>
      <div className="grid min-w-0 gap-4 sm:grid-cols-2">
        <div className="min-w-0 space-y-1">
          <h6 id={`${id}-departments`} className="font-medium">{t.departmentPath}</h6>
          <p aria-live="polite" className="text-xs text-muted-foreground">{formatMessage(t.membershipShown, { shown: departments.length, total: first.departmentCount })}</p>
          {departments.length ? <div tabIndex={0} role="region" aria-labelledby={`${id}-departments`} className={scrollClass}>
            <ol className="list-decimal space-y-2 pl-5">{departments.map(renderEntry)}</ol>
          </div>
            : <p className="text-muted-foreground">{t.noDepartments}</p>}
        </div>
        <div className="min-w-0 space-y-1">
          <h6 id={`${id}-groups`} className="font-medium">{t.directGroups}</h6>
          <p aria-live="polite" className="text-xs text-muted-foreground">{formatMessage(t.membershipShown, { shown: groups.length, total: first.groupCount })}</p>
          {groups.length ? <div tabIndex={0} role="region" aria-labelledby={`${id}-groups`} className={scrollClass}>
            <ul className="space-y-2">{groups.map(renderEntry)}</ul>
          </div>
            : <p className="text-muted-foreground">{t.noGroups}</p>}
        </div>
      </div>
      {more && <Button type="button" variant="outline" size="sm"
        className="h-auto min-h-10 whitespace-normal" disabled={disabled} onClick={loadMore}>{t.loadMore}</Button>}
    </section>
  );
}

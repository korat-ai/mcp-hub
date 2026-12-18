/** Match only the two Access pages, including case and trailing-slash variants. */
export function normalizeAccessPath(pathname: string): '/grants' | '/connected-apps' | undefined {
  const path = pathname.toLowerCase().replace(/\/$/, '');
  return path === '/grants' || path === '/connected-apps' ? path : undefined;
}

/** Access groups two pages under a link whose destination remains /grants. */
export function accessNavigationCurrent(pathname: string): 'page' | 'location' | undefined {
  const path = normalizeAccessPath(pathname);
  if (path === '/grants') return 'page';
  if (path === '/connected-apps') return 'location';
  return undefined;
}

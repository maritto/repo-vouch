import { Routes, UrlMatchResult, UrlSegment } from '@angular/router';

/**
 * `/repo/{slug}`: `{slug}` is `host/owner/name` as path segments (api-web.md 7). Everything after
 * `/repo/` is consumed and joined back with `/` into the `slug` parameter, which the page sends to
 * the API as `repository` without validating it.
 */
export function repoSlugMatcher(segments: UrlSegment[]): UrlMatchResult | null {
  if (segments.length < 2 || segments[0].path !== 'repo') {
    return null;
  }
  const slug = segments
    .slice(1)
    .map((s) => s.path)
    .join('/');
  return { consumed: segments, posParams: { slug: new UrlSegment(slug, {}) } };
}

export const routes: Routes = [
  {
    path: '',
    pathMatch: 'full',
    title: 'Is this repository safe to use?',
    loadComponent: () => import('./pages/home.page').then((m) => m.HomePage),
  },
  {
    matcher: repoSlugMatcher,
    title: 'Repository',
    loadComponent: () => import('./pages/repo.page').then((m) => m.RepoPage),
  },
  {
    path: 'reports/:id',
    title: 'Report',
    loadComponent: () => import('./pages/report.page').then((m) => m.ReportPage),
  },
  {
    path: 'requests/:id',
    title: 'Check status',
    loadComponent: () => import('./pages/request.page').then((m) => m.RequestPage),
  },
  {
    path: 'about',
    title: 'About',
    loadComponent: () => import('./pages/about.page').then((m) => m.AboutPage),
  },
  {
    path: '**',
    title: 'Not found',
    loadComponent: () => import('./pages/not-found.page').then((m) => m.NotFoundPage),
  },
];

import { UrlSegment } from '@angular/router';
import { repoSlugMatcher } from './app.routes';

const segs = (...paths: string[]) => paths.map((p) => new UrlSegment(p, {}));

describe('repoSlugMatcher', () => {
  it('joins every segment after /repo/ into the slug', () => {
    const m = repoSlugMatcher(segs('repo', 'github.com', 'acme-labs', 'fast-json'));
    expect(m?.consumed.length).toBe(4);
    expect(m?.posParams?.['slug'].path).toBe('github.com/acme-labs/fast-json');
  });

  it('passes nested owners through unvalidated (e.g. GitLab groups)', () => {
    const m = repoSlugMatcher(segs('repo', 'gitlab.com', 'group', 'sub', 'name'));
    expect(m?.posParams?.['slug'].path).toBe('gitlab.com/group/sub/name');
  });

  it('does not match other routes or a bare /repo', () => {
    expect(repoSlugMatcher(segs('repo'))).toBeNull();
    expect(repoSlugMatcher(segs('reports', 'rpt_1'))).toBeNull();
  });
});

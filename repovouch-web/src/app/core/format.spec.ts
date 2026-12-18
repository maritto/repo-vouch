import { reportSummary, serverInfo } from '../../testing/fixtures';
import {
  categoryLabel,
  describeRef,
  formatDuration,
  isOutdated,
  locationText,
  refQueryParams,
  repoRouteCommands,
  safeContactUrl,
  safeHttpUrl,
  skipReasonLabel,
} from './format';

describe('format helpers', () => {
  it('only allows http(s) URLs for links (api-web.md 8.3)', () => {
    expect(safeHttpUrl('https://github.com/a/b/blob/x/f.js#L1-L2')).toBe('https://github.com/a/b/blob/x/f.js#L1-L2');
    expect(safeHttpUrl('http://example.org/')).toBe('http://example.org/');
    expect(safeHttpUrl('javascript:alert(1)')).toBeNull();
    expect(safeHttpUrl('data:text/html,<b>x</b>')).toBeNull();
    expect(safeHttpUrl('/relative')).toBeNull();
    expect(safeHttpUrl(null)).toBeNull();
    expect(safeContactUrl('mailto:security@example.org')).toBe('mailto:security@example.org');
    expect(safeContactUrl('javascript:alert(1)')).toBeNull();
  });

  it('describes refs', () => {
    expect(describeRef({ type: 'default_branch', name: 'main' })).toBe('default branch (main)');
    expect(describeRef({ type: 'default_branch', name: null })).toBe('default branch');
    expect(describeRef({ type: 'tag', name: 'v1.2.0' })).toBe('tag v1.2.0');
    expect(describeRef({ type: 'commit', name: '3f2a9c1d8e7b6a5f4c3d2e1f0a9b8c7d6e5f4a3b' })).toBe(
      'commit 3f2a9c1d8e7b',
    );
  });

  it('maps refs back to /repo query params', () => {
    expect(refQueryParams({ type: 'default_branch', name: 'main' })).toEqual({});
    expect(refQueryParams({ type: 'tag', name: 'v1' })).toEqual({ ref: 'v1', refType: 'tag' });
  });

  it('builds /repo route commands from a slug', () => {
    expect(repoRouteCommands('github.com/acme-labs/fast-json')).toEqual([
      '/repo',
      'github.com',
      'acme-labs',
      'fast-json',
    ]);
  });

  it('formats durations', () => {
    expect(formatDuration(86400)).toBe('1 day');
    expect(formatDuration(2592000)).toBe('30 days');
    expect(formatDuration(7200)).toBe('2 hours');
    expect(formatDuration(90)).toBe('about 2 minutes');
  });

  it('flags outdated reports by isLatest and engineVersion, not by model (api-web.md 8.4)', () => {
    expect(isOutdated(reportSummary(), serverInfo())).toBe(false);
    expect(isOutdated(reportSummary({ isLatest: false }), serverInfo())).toBe(true);
    expect(isOutdated(reportSummary(), serverInfo({ engineVersion: '1.1.0' }))).toBe(true);
    expect(isOutdated(reportSummary(), serverInfo({ review: { available: true, model: 'other' } }))).toBe(false);
  });

  it('labels categories and skip reasons, with generic fallbacks for unknown values', () => {
    expect(categoryLabel('remote_code_execution')).toBe('Remote code execution');
    expect(categoryLabel('brand_new')).toBe('Other');
    expect(skipReasonLabel('vendored')).toBe('third-party code');
    expect(skipReasonLabel('budget')).toBe('over the review budget');
    expect(skipReasonLabel('brand_new')).toBe('brand new');
  });

  it('formats locations', () => {
    expect(locationText({ path: 'a/b.js', startLine: 3, endLine: 21, url: null })).toBe('a/b.js:3-21');
    expect(locationText({ path: 'a/b.js', startLine: null, endLine: null, url: null })).toBe('a/b.js');
  });
});

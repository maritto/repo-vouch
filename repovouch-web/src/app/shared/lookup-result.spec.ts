import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { InfoService } from '../core/info.service';
import { LookupResult, ServerInfo } from '../core/models';
import {
  OTHER_SHA,
  SHA,
  checkRequest,
  confirmedLookup,
  report,
  reportSummary,
  serverInfo,
  uncheckedLookup,
  unconfirmedLookup,
} from '../../testing/fixtures';
import { createFakeApi, provideFakeApi } from '../../testing/fake-api';
import { LookupResultView } from './lookup-result';

describe('LookupResultView (api-web.md 8.1)', () => {
  async function render(result: LookupResult, info: ServerInfo = serverInfo()): Promise<HTMLElement> {
    TestBed.configureTestingModule({
      providers: [provideRouter([]), provideFakeApi(createFakeApi(info))],
    });
    await TestBed.inject(InfoService).ensure();
    const fixture = TestBed.createComponent(LookupResultView);
    fixture.componentRef.setInput('result', result);
    fixture.componentRef.setInput('target', { repository: result.repository.slug });
    await fixture.whenStable();
    return fixture.nativeElement as HTMLElement;
  }

  const headline = (el: HTMLElement) => el.querySelector('#lookup-headline')?.textContent?.trim();
  const buttons = (el: HTMLElement) => Array.from(el.querySelectorAll('button')).map((b) => b.textContent?.trim());

  describe('confirmed', () => {
    it('shows the full report: verdict, summary, commit, observation time, reasons, coverage, provenance', async () => {
      const el = await render(confirmedLookup());
      expect(el.querySelector('.verdict--scary')).not.toBeNull();
      expect(el.querySelector('.verdict-summary__text')?.textContent).toContain('A JSON parsing library');
      expect(el.querySelector('code.sha')?.textContent).toBe(SHA);
      expect(el.querySelector('.observed')?.textContent).toContain('default branch (main) pointed to this commit when last observed at');
      expect(el.querySelectorAll('.reason').length).toBe(2);
      expect(el.querySelector('.reason a')?.textContent).toBe('scripts/install.js:12-38');
      expect(el.textContent).toContain('212 files reviewed, 4 skipped.');
      expect(el.querySelector('.skipped')).toBeNull();
      expect(el.querySelector('.provenance')?.textContent).toContain('Reviewed by claude-opus-5-5 (engine 1.0.0)');
      expect(el.querySelector('a[href="/reports/rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD"]')).not.toBeNull();
      expect(buttons(el)).not.toContain('Re-check');
    });

    it('offers "Re-check" when canRequestCheck is true', async () => {
      const el = await render(confirmedLookup({ canRequestCheck: true }));
      expect(buttons(el)).toContain('Re-check');
    });

    it('shows "cannot run new checks" instead of "Re-check" when review is unavailable', async () => {
      const el = await render(
        confirmedLookup({ canRequestCheck: true }),
        serverInfo({ review: { available: false, model: 'claude-opus-5-5' } }),
      );
      expect(buttons(el)).not.toContain('Re-check');
      expect(el.textContent).toContain('This instance cannot run new checks at the moment.');
    });

    it('adds the disclaimer to "safe"', async () => {
      const el = await render(
        confirmedLookup({ report: report({ verdict: 'safe', summary: 'A small CLI.', reasons: [] }) }),
      );
      expect(el.querySelector('.verdict--safe')).not.toBeNull();
      expect(el.querySelector('.disclaimer')?.textContent).toContain('not a guarantee');
      expect(el.querySelector('.reason')).toBeNull();
    });
  });

  describe('ref_unconfirmed', () => {
    it.each([
      ['commit_not_checked', 'This commit has not been checked.'],
      ['ref_not_seen', 'This branch or tag has not been checked.'],
      ['something_new', 'This ref cannot be confirmed.'],
    ])('reason %s → headline', async (reason, text) => {
      const el = await render(unconfirmedLookup({ reason }));
      expect(headline(el)).toBe(text);
    });

    it('ref_stale names the last commit and observation time', async () => {
      const el = await render(
        unconfirmedLookup({
          reason: 'ref_stale',
          ref: { type: 'branch', name: 'main' },
          resolvedCommitSha: SHA,
          refObservedAt: '2026-12-12T09:14:06Z',
          related: {
            refLastReport: reportSummary(),
            defaultBranchReport: reportSummary(),
            latestReport: reportSummary(),
            reportedCommitCount: 1,
          },
        }),
      );
      expect(headline(el)).toMatch(new RegExp(`^This branch was last checked at commit ${SHA} on .+\\. It may have changed since\\.$`));
    });

    it('never shows a verdict colour for the requested ref; related info is separate and labelled', async () => {
      const el = await render(unconfirmedLookup());
      const main = el.querySelector('.unconfirmed') as HTMLElement;
      expect(main.querySelector('.verdict')).toBeNull();
      expect(main.textContent).toContain('Not confirmed');

      const related = el.querySelector('.related') as HTMLElement;
      expect(related.querySelector('h3')?.textContent).toBe('What we know about this repository');
      expect(related.textContent).toContain('other commits');
      expect(related.textContent).toContain(`commit ${OTHER_SHA.slice(0, 12)}`);
      // defaultBranchReport and latestReport are the same report: shown once with both labels.
      const cards = related.querySelectorAll('rv-report-summary-card');
      expect(cards.length).toBe(1);
      const heading = related.querySelector('.report-card__heading')?.textContent ?? '';
      expect(heading).toContain('Default branch main as last observed (commit 3f2a9c1d8e7b)');
      expect(heading).toContain('Most recent check of this repository (commit 3f2a9c1d8e7b)');
    });

    it('offers "Request check of this ref" and the public-results note', async () => {
      const el = await render(unconfirmedLookup());
      expect(buttons(el)).toContain('Request check of this ref');
      expect(el.textContent).toContain('Every check is public');
    });
  });

  describe('repository_unchecked', () => {
    it('says the repository has not been checked and offers "Request check"', async () => {
      const el = await render(uncheckedLookup());
      expect(headline(el)).toBe('This repository has not been checked.');
      expect(buttons(el)).toContain('Request check');
      expect(el.querySelector('.verdict')).toBeNull();
    });

    it('replaces the action with the live request status when a request is pending', async () => {
      const el = await render(
        uncheckedLookup({ pendingRequest: checkRequest({ status: 'queued', queuePosition: 2 }), canRequestCheck: false }),
      );
      expect(buttons(el)).not.toContain('Request check');
      const status = el.querySelector('rv-request-status');
      expect(status?.textContent).toContain('Queued (position 2)');
      expect(status?.querySelector('a[href="/requests/req_01JF2ZA6H3V8D5KQ9X2TBWN7CM"]')).not.toBeNull();
    });

    it('explains the disabled mode with the operator contact instead of a button', async () => {
      const el = await render(
        uncheckedLookup(),
        serverInfo({ access: { anonymousRead: true, anonymousSubmission: 'disabled' } }),
      );
      expect(buttons(el)).not.toContain('Request check');
      expect(el.textContent).toContain('with a token issued by the operator');
      expect(el.querySelector('a[href="mailto:security@example.org"]')).not.toBeNull();
    });

    it('hides the action when canRequestCheck is false', async () => {
      const el = await render(uncheckedLookup({ canRequestCheck: false }));
      expect(buttons(el)).not.toContain('Request check');
    });
  });
});

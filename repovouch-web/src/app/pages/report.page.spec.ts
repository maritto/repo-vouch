import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { ApiError } from '../core/api-error';
import { InfoService } from '../core/info.service';
import { Report, ServerInfo } from '../core/models';
import { SHA, problem, report, serverInfo } from '../../testing/fixtures';
import { FakeApi, createFakeApi, provideFakeApi } from '../../testing/fake-api';
import { ReportPage } from './report.page';

describe('ReportPage (api-web.md 5.5, 8.4)', () => {
  let api: FakeApi;

  async function render(result: Report | ApiError, info: ServerInfo = serverInfo()): Promise<HTMLElement> {
    api = createFakeApi(info);
    api.getReport.mockImplementation(async () => {
      if (result instanceof ApiError) throw result;
      return result;
    });
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideFakeApi(api)] });
    await TestBed.inject(InfoService).ensure();
    const fixture = TestBed.createComponent(ReportPage);
    fixture.componentRef.setInput('id', 'rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD');
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r));
    await fixture.whenStable();
    return fixture.nativeElement as HTMLElement;
  }

  it('shows verdict, summary, commit, reasons with file links, coverage, skipped files and provenance', async () => {
    const el = await render(report());
    expect(api.getReport).toHaveBeenCalledWith('rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD');
    expect(el.querySelector('.verdict-summary .verdict--scary')?.textContent).toContain('Scary');
    expect(el.querySelector('.verdict-summary__text')?.textContent).toContain('A JSON parsing library');
    expect(el.textContent).toContain(SHA);

    const reasons = Array.from(el.querySelectorAll('.reason'));
    expect(reasons.map((r) => r.querySelector('.reason__title')?.textContent)).toEqual([
      'Installing the package downloads and runs a prebuilt binary',
      'Sends anonymous usage statistics on first use',
    ]);
    expect(reasons[0].textContent).toContain('Remote code execution');
    expect(reasons[1].textContent).toContain('Data exfiltration');
    const link = reasons[0].querySelector('a') as HTMLAnchorElement;
    expect(link.textContent).toBe('scripts/install.js:12-38');
    expect(link.getAttribute('href')).toBe(
      `https://github.com/acme-labs/fast-json/blob/${SHA}/scripts/install.js#L12-L38`,
    );
    expect(link.getAttribute('rel')).toBe('noopener noreferrer nofollow');

    expect(el.textContent).toContain('212 files reviewed, 4 skipped.');
    expect(el.textContent).toContain('Skipped: generated');
    expect(el.textContent).toContain('Skipped: binary');
    expect(el.textContent).toContain('dist/ (2 files)');
    expect(el.textContent).not.toContain('The list shows');
    expect(el.querySelector('.provenance')?.textContent).toContain('Reviewed by claude-opus-5-5 (engine 1.0.0) on');
    expect(el.querySelector('.callout')).toBeNull();
    expect(el.querySelector('.disclaimer')).toBeNull();
    expect(el.textContent).not.toContain('Partial review');
  });

  it('shows the safe disclaimer and no reasons section for a safe report', async () => {
    const el = await render(report({ verdict: 'safe', summary: 'A small CLI.', reasons: [] }));
    expect(el.querySelector('.verdict--safe')?.textContent).toContain('Safe');
    expect(el.querySelector('.disclaimer')?.textContent).toBe(
      'An AI reviewer read this commit and found nothing concerning. This is not a guarantee.',
    );
    expect(el.querySelector('#reasons-title')).toBeNull();
  });

  it('labels a partial review and says when the skipped list is incomplete', async () => {
    const el = await render(
      report({
        coverage: { status: 'partial', filesReviewed: 900, filesSkipped: 150 },
        skipped: [{ path: 'src/huge/', reason: 'budget', files: 140 }],
      }),
    );
    expect(el.querySelector('.tag--warn')?.textContent).toBe('Partial review: some source files were not reviewed');
    expect(el.textContent).toContain('Skipped: over the review budget');
    expect(el.textContent).toContain('The list shows 140 of 150 skipped files.');
  });

  it('marks reports from another engine version as outdated with a fresh-lookup link', async () => {
    const el = await render(report(), serverInfo({ engineVersion: '2.0.0' }));
    expect(el.textContent).toContain('Outdated report.');
    const link = el.querySelector('a[href*="refType=commit"]') as HTMLAnchorElement;
    expect(link.getAttribute('href')).toBe(`/repo/github.com/acme-labs/fast-json?ref=${SHA}&refType=commit`);
  });

  it('does not call a report written by another model than the default outdated', async () => {
    const el = await render(report(), serverInfo({ review: { available: true, model: 'claude-next' } }));
    expect(el.querySelector('.provenance')?.textContent).toContain('Reviewed by claude-opus-5-5 (engine 1.0.0) on');
    expect(el.textContent).not.toContain('Outdated report.');
  });

  it('marks superseded reports as outdated', async () => {
    const el = await render(report({ isLatest: false }));
    expect(el.textContent).toContain('A newer report exists for this commit.');
  });

  it('renders a not-found page for 404', async () => {
    const el = await render(
      ApiError.fromHttpError(new HttpErrorResponse({ status: 404, error: problem('not_found', 404) })),
    );
    expect(el.querySelector('h1')?.textContent).toBe('Report not found');
  });

  it('renders a generic failure with retry and trace ID for 5xx', async () => {
    const el = await render(
      ApiError.fromHttpError(new HttpErrorResponse({ status: 500, error: problem('internal_error', 500) })),
    );
    expect(el.querySelector('[role="alert"]')?.textContent).toContain('trace-123');
    expect(el.querySelector('[role="alert"] button')?.textContent).toContain('Try again');
  });
});

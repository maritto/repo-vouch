import { Type } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { multiModelReport, report, reportSummary } from '../../testing/fixtures';
import { createFakeApi, provideFakeApi } from '../../testing/fake-api';
import { Report } from '../core/models';
import { ReportDetails } from './report-details';
import { VerdictSummary } from './verdict-summary';

const hostile: Report = report({
  verdict: 'unsafe',
  summary: 'Summary with <img src=x onerror=alert(1)> and **markdown** https://evil.example',
  reasons: [
    {
      level: 'unsafe',
      category: 'something_new',
      title: 'Title with <b>markup</b>',
      explanation: 'Explanation <script>alert(2)</script> [link](javascript:alert(3))',
      locations: [
        { path: '<svg onload=alert(4)>.js', startLine: 10, endLine: 12, url: 'javascript:alert(5)' },
        { path: 'whole-file.js', startLine: null, endLine: null, url: null },
        { path: 'ok.js', startLine: 1, endLine: 1, url: 'https://github.com/a/b/blob/x/ok.js#L1-L1' },
      ],
    },
  ],
  skipped: [{ path: '<i>dir</i>/', reason: 'new_reason', files: 3 }],
});

describe('Untrusted report text (api-web.md 8.3)', () => {
  async function render<T>(component: Type<T>, inputs: Record<string, unknown>) {
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideFakeApi(createFakeApi())] });
    const fixture = TestBed.createComponent(component);
    for (const [k, v] of Object.entries(inputs)) fixture.componentRef.setInput(k, v);
    await fixture.whenStable();
    return fixture.nativeElement as HTMLElement;
  }

  it('renders summary as plain text and never links URLs inside it', async () => {
    const el = await render(VerdictSummary, { report: hostile });
    expect(el.querySelector('img, a, strong')).toBeNull();
    expect(el.querySelector('.verdict-summary__text')?.textContent).toBe(hostile.summary);
    expect(el.querySelector('.verdict--unsafe')?.textContent).toContain('Unsafe');
  });

  it('renders titles, explanations and paths as plain text; links only http(s) urls', async () => {
    const el = await render(ReportDetails, { report: hostile, showSkipped: true });
    expect(el.querySelector('b, script, svg, i, img')).toBeNull();
    expect(el.querySelector('.reason__title')?.textContent).toBe('Title with <b>markup</b>');
    expect(el.querySelector('.reason__text')?.textContent).toBe(hostile.reasons[0].explanation);
    // Unknown category falls back to "Other"; level is shown as a badge.
    expect(el.querySelector('.reason__head')?.textContent).toContain('Other');
    expect(el.querySelector('.reason__head .verdict--unsafe')?.textContent).toContain('Level: Unsafe');

    const links = Array.from(el.querySelectorAll('.reason__locations a'));
    expect(links.map((a) => a.getAttribute('href'))).toEqual(['https://github.com/a/b/blob/x/ok.js#L1-L1']);
    expect(links[0].textContent).toBe('ok.js:1-1');
    const items = Array.from(el.querySelectorAll('.reason__locations li')).map((li) => li.textContent?.trim());
    expect(items).toEqual(['<svg onload=alert(4)>.js:10-12', 'whole-file.js', 'ok.js:1-1']);

    expect(el.textContent).toContain('Skipped: new reason');
    expect(el.textContent).toContain('<i>dir</i>/');
  });
});

describe('Who decided and model reviews (api-web.md 8.4)', () => {
  async function render<T>(component: Type<T>, inputs: Record<string, unknown>) {
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideFakeApi(createFakeApi())] });
    const fixture = TestBed.createComponent(component);
    for (const [k, v] of Object.entries(inputs)) fixture.componentRef.setInput(k, v);
    await fixture.whenStable();
    return fixture.nativeElement as HTMLElement;
  }

  it('names the single reviewing model next to the badge', async () => {
    const el = await render(VerdictSummary, { report: reportSummary() });
    expect(el.querySelector('.who-decided')?.textContent?.trim()).toBe('Reviewed by claude-opus-5-5');
  });

  it('shows the vote and every reviewer, including a failed one, when several models voted', async () => {
    const el = await render(VerdictSummary, { report: multiModelReport() });
    const text = el.querySelector('.who-decided')?.textContent?.replace(/\s+/g, ' ');
    expect(text).toContain('Majority of 3 models: 1 safe, 2 scary, 0 unsafe.');
    const items = Array.from(el.querySelectorAll('.who-decided__list li')).map((li) => li.textContent?.trim());
    expect(items).toEqual(['claude-opus-5-5: scary', 'gpt-5: safe', 'local-llama: scary', 'flaky-model: failed']);
    // The API's verdict is shown as given.
    expect(el.querySelector('.verdict--scary')).not.toBeNull();
  });

  it('shows no model review blocks for a single-model report', async () => {
    const el = await render(ReportDetails, { report: report() });
    expect(el.querySelector('.model-review')).toBeNull();
    expect(el.textContent).not.toContain('Model reviews');
  });

  it('shows one block per model review with its own verdict, summary, reasons or failure', async () => {
    const r = multiModelReport();
    const el = await render(ReportDetails, { report: r });
    expect(el.textContent).toContain('The verdict above is the majority vote of these 4 reviews');
    expect(el.textContent).toContain('a tie goes to the more severe verdict');
    const blocks = Array.from(el.querySelectorAll('.model-review'));
    expect(blocks.length).toBe(4);
    expect(blocks.map((b) => b.querySelector('.model-review__head span')?.textContent?.trim())).toEqual([
      'claude-opus-5-5',
      'gpt-5',
      'local-llama (llama-4-70b)',
      'flaky-model',
    ]);
    expect(blocks[1].querySelector('.verdict--safe')).not.toBeNull();
    expect(blocks[1].querySelector('.model-review__summary')?.textContent).toBe(r.reviews[1].summary);
    expect(blocks[1].querySelector('.reason')).toBeNull();
    expect(blocks[2].querySelectorAll('.reason').length).toBe(1);
    expect(blocks[2].querySelector('h4.reason__title')?.textContent).toBe(r.reasons[0].title);
    expect(blocks[3].querySelector('.verdict')).toBeNull();
    expect(blocks[3].textContent).toContain('This model did not produce a verdict.');
    expect(blocks[3].textContent).toContain("The reviewer's answer was unusable twice.");
    expect(el.querySelector('.provenance')?.textContent).toContain('Reviewed by claude-opus-5-5 (engine 1.0.0) on');
  });

  it('renders model review summaries and reasons as plain text', async () => {
    const base = multiModelReport();
    const reviews = base.reviews.map((rv, i) =>
      i === 1 ? { ...rv, summary: '<img src=x onerror=alert(1)> *bold*', reasons: hostile.reasons, verdict: 'unsafe' as const } : rv,
    );
    const el = await render(ReportDetails, { report: { ...base, reviews } });
    expect(el.querySelector('img, b, script, svg')).toBeNull();
    expect(el.querySelectorAll('.model-review')[1].querySelector('.model-review__summary')?.textContent).toBe(
      '<img src=x onerror=alert(1)> *bold*',
    );
  });
});

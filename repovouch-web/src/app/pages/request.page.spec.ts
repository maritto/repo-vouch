import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { checkRequest, reportSummary } from '../../testing/fixtures';
import { FakeApi, createFakeApi, provideFakeApi } from '../../testing/fake-api';
import { RequestPage } from './request.page';

describe('RequestPage (api-web.md 5.4)', () => {
  let api: FakeApi;

  beforeEach(() => {
    api = createFakeApi();
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideFakeApi(api)] });
  });

  async function render(id: string) {
    const fixture = TestBed.createComponent(RequestPage);
    fixture.componentRef.setInput('id', id);
    await fixture.whenStable();
    await vi.waitFor(() => expect(api.getCheckRequest).toHaveBeenCalled());
    await fixture.whenStable();
    return fixture.nativeElement as HTMLElement;
  }

  it('shows a completed request with its verdict, summary, commit and a link to the report', async () => {
    api.getCheckRequest.mockResolvedValue(
      checkRequest({
        status: 'completed',
        report: reportSummary(),
        resolvedCommitSha: reportSummary().commitSha,
        pollAfterSeconds: null,
        queuePosition: null,
      }),
    );
    const el = await render('req_01JF2ZA6H3V8D5KQ9X2TBWN7CM');
    expect(api.getCheckRequest).toHaveBeenCalledWith('req_01JF2ZA6H3V8D5KQ9X2TBWN7CM', { readRetry: false });
    expect(el.textContent).toContain('Completed');
    expect(el.querySelector('.verdict--scary')).not.toBeNull();
    expect(el.querySelector('.verdict-summary__text')?.textContent).toContain('A JSON parsing library');
    expect(el.querySelector('a[href="/reports/rpt_01JEY5C9P4H7RWA2T6M3ZKX8QD"]')?.textContent).toContain(
      'View full report',
    );
  });

  it('shows a failed request with its reason and, when retryable, a way to request again', async () => {
    api.getCheckRequest.mockResolvedValue(
      checkRequest({
        status: 'failed',
        ref: { type: 'branch', name: 'release-2' },
        failure: { code: 'upstream_unavailable', message: 'GitHub could not be reached.', retryable: true },
        pollAfterSeconds: null,
        queuePosition: null,
      }),
    );
    const el = await render('req_01JF2ZA6H3V8D5KQ9X2TBWN7CM');
    expect(el.textContent).toContain('GitHub could not be reached.');
    expect(el.querySelector('a[href="/repo/github.com/acme-labs/fast-json?ref=release-2&refType=branch"]')).not.toBeNull();
  });

  it('explains review_declined without showing a verdict', async () => {
    api.getCheckRequest.mockResolvedValue(
      checkRequest({
        status: 'failed',
        failure: {
          code: 'review_declined',
          message: 'The reviewer model declined to review this repository. No verdict was produced.',
          retryable: false,
        },
        pollAfterSeconds: null,
        queuePosition: null,
      }),
    );
    const el = await render('req_01JF2ZA6H3V8D5KQ9X2TBWN7CM');
    expect(el.textContent).toContain('No verdict was produced.');
    expect(el.textContent).toContain('The AI reviewer declined to review this repository. This is not a verdict.');
    expect(el.querySelector('.verdict')).toBeNull();
  });

  it('shows queue position while queued', async () => {
    api.getCheckRequest.mockResolvedValue(checkRequest({ status: 'queued', queuePosition: 3, pollAfterSeconds: 10 }));
    const el = await render('req_01JF2ZA6H3V8D5KQ9X2TBWN7CM');
    expect(el.textContent).toContain('Queued (position 3)');
    expect(el.textContent).toContain('This page updates automatically');
  });
});

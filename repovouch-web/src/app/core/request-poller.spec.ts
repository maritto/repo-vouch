import { HttpErrorResponse, HttpHeaders } from '@angular/common/http';
import { checkRequest, problem, reportSummary } from '../../testing/fixtures';
import { ApiError } from './api-error';
import { ApiService } from './api.service';
import { CheckRequest } from './models';
import { RequestPoller } from './request-poller';

class FakeDoc extends EventTarget {
  hidden = false;
  setHidden(h: boolean) {
    this.hidden = h;
    this.dispatchEvent(new Event('visibilitychange'));
  }
}

describe('RequestPoller (api-web.md 5.4)', () => {
  let get: ReturnType<typeof vi.fn>;
  let doc: FakeDoc;
  let poller: RequestPoller;
  let terminal: CheckRequest[];

  beforeEach(() => {
    vi.useFakeTimers();
    get = vi.fn();
    doc = new FakeDoc();
    terminal = [];
    poller = new RequestPoller({ getCheckRequest: get } as unknown as ApiService, doc as unknown as Document, {
      onTerminal: (r) => terminal.push(r),
    });
  });

  afterEach(() => {
    poller.destroy();
    vi.useRealTimers();
  });

  const queued = (s = 5) => checkRequest({ status: 'queued', pollAfterSeconds: s });
  const running = (s = 3) => checkRequest({ status: 'running', pollAfterSeconds: s, queuePosition: null });
  const completed = () =>
    checkRequest({ status: 'completed', pollAfterSeconds: null, queuePosition: null, report: reportSummary() });

  it('waits pollAfterSeconds between polls and stops on completed', async () => {
    get.mockResolvedValueOnce(queued(5)).mockResolvedValueOnce(running(3)).mockResolvedValueOnce(completed());
    poller.start('req_1');
    await vi.advanceTimersByTimeAsync(0);
    expect(get).toHaveBeenCalledTimes(1);
    expect(get).toHaveBeenCalledWith('req_1', { readRetry: false });

    await vi.advanceTimersByTimeAsync(4999);
    expect(get).toHaveBeenCalledTimes(1); // never faster than pollAfterSeconds
    await vi.advanceTimersByTimeAsync(1);
    expect(get).toHaveBeenCalledTimes(2);
    expect(poller.request()?.status).toBe('running');

    await vi.advanceTimersByTimeAsync(3000);
    expect(get).toHaveBeenCalledTimes(3);
    expect(poller.request()?.status).toBe('completed');
    expect(terminal).toHaveLength(1);

    await vi.advanceTimersByTimeAsync(120_000);
    expect(get).toHaveBeenCalledTimes(3);
  });

  it('uses a non-terminal initial state and polls only after its pollAfterSeconds', async () => {
    get.mockResolvedValue(completed());
    poller.start(queued(10).id, queued(10));
    await vi.advanceTimersByTimeAsync(9_999);
    expect(get).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    expect(get).toHaveBeenCalledTimes(1);
  });

  it('does not poll at all for a terminal initial state (already_current)', async () => {
    poller.start(completed().id, completed());
    await vi.advanceTimersByTimeAsync(60_000);
    expect(get).not.toHaveBeenCalled();
    expect(terminal).toHaveLength(1);
  });

  it('pauses while the document is hidden and resumes with one immediate poll', async () => {
    get.mockResolvedValue(queued(5));
    poller.start('req_1');
    await vi.advanceTimersByTimeAsync(0);
    expect(get).toHaveBeenCalledTimes(1);

    doc.setHidden(true);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(get).toHaveBeenCalledTimes(1);
    expect(poller.hiddenPaused()).toBe(true);

    doc.setHidden(false);
    await vi.advanceTimersByTimeAsync(0);
    expect(get).toHaveBeenCalledTimes(2);
    expect(poller.hiddenPaused()).toBe(false);
  });

  it('on visibility return before pollAfterSeconds elapsed, waits for the remainder', async () => {
    get.mockResolvedValue(queued(10));
    poller.start('req_1');
    await vi.advanceTimersByTimeAsync(0);
    doc.setHidden(true);
    await vi.advanceTimersByTimeAsync(2_000);
    doc.setHidden(false);
    await vi.advanceTimersByTimeAsync(7_999);
    expect(get).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(get).toHaveBeenCalledTimes(2);
  });

  it('on 429 pauses for Retry-After seconds, then resumes', async () => {
    const limited = ApiError.fromHttpError(
      new HttpErrorResponse({
        status: 429,
        error: problem('rate_limited', 429, { bucket: 'read', retryAfterSeconds: 20 }),
        headers: new HttpHeaders({ 'Retry-After': '20' }),
      }),
    );
    get.mockRejectedValueOnce(limited).mockResolvedValueOnce(completed());
    poller.start('req_1');
    await vi.advanceTimersByTimeAsync(0);
    expect(poller.rateLimitedUntil()).not.toBeNull();
    await vi.advanceTimersByTimeAsync(19_999);
    expect(get).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(get).toHaveBeenCalledTimes(2);
    expect(poller.request()?.status).toBe('completed');
    expect(poller.rateLimitedUntil()).toBeNull();
  });

  it('marks unknown requests as not found and stops', async () => {
    get.mockRejectedValue(
      ApiError.fromHttpError(new HttpErrorResponse({ status: 404, error: problem('not_found', 404) })),
    );
    poller.start('req_missing');
    await vi.advanceTimersByTimeAsync(0);
    expect(poller.notFound()).toBe(true);
    await vi.advanceTimersByTimeAsync(120_000);
    expect(get).toHaveBeenCalledTimes(1);
  });

  it('backs off on network errors and gives up after repeated failures', async () => {
    get.mockRejectedValue(ApiError.fromHttpError(new HttpErrorResponse({ status: 0 })));
    poller.start('req_1');
    await vi.advanceTimersByTimeAsync(0);
    expect(poller.error()?.kind).toBe('network');
    await vi.advanceTimersByTimeAsync(5_000 + 10_000 + 20_000 + 40_000);
    expect(get).toHaveBeenCalledTimes(5);
    expect(poller.gaveUp()).toBe(true);
    await vi.advanceTimersByTimeAsync(300_000);
    expect(get).toHaveBeenCalledTimes(5);

    get.mockResolvedValueOnce(completed());
    poller.retryNow();
    await vi.advanceTimersByTimeAsync(0);
    expect(poller.request()?.status).toBe('completed');
  });
});

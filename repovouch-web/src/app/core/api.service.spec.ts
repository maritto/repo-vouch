import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { checkRequest, modelList, problem, serverInfo } from '../../testing/fixtures';
import { ApiError } from './api-error';
import { ApiService } from './api.service';
import { ConfigService } from './config.service';
import { NoticeService } from './notice.service';

describe('ApiService', () => {
  let api: ApiService;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    api = TestBed.inject(ApiService);
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => {
    vi.useRealTimers();
    http.verify();
  });

  it('calls /info under the configured base URL, anonymously and without cookies', async () => {
    const p = api.getInfo();
    const req = http.expectOne('/api/v1/info');
    expect(req.request.method).toBe('GET');
    expect(req.request.headers.get('Accept')).toBe('application/json');
    expect(req.request.headers.has('Authorization')).toBe(false);
    expect(req.request.withCredentials).toBe(false);
    expect(req.request.credentials).toBe('omit');
    req.flush(serverInfo());
    expect((await p).name).toBe('RepoVouch at example.org');
  });

  it('uses an absolute apiBaseUrl from config.json', async () => {
    const config = TestBed.inject(ConfigService);
    (config as unknown as { _config: { set(v: unknown): void } })._config.set({
      apiBaseUrl: 'https://api.example.org/api/v1',
    });
    const p = api.getReport('rpt_X');
    http.expectOne('https://api.example.org/api/v1/reports/rpt_X').flush({ id: 'rpt_X' });
    await p;
  });

  it('sends the lookup input as typed (trimmed); refType only together with a ref', async () => {
    const p1 = api.lookup({ repository: '  https://github.com/acme-labs/fast-json  ', refType: 'branch' });
    const r1 = http.expectOne((r) => r.url === '/api/v1/lookup');
    expect(r1.request.params.get('repository')).toBe('https://github.com/acme-labs/fast-json');
    expect(r1.request.params.has('ref')).toBe(false);
    expect(r1.request.params.has('refType')).toBe(false);
    r1.flush({});
    await p1;

    const p2 = api.lookup({ repository: 'acme-labs/fast-json', ref: ' main ', refType: 'branch' });
    const r2 = http.expectOne((r) => r.url === '/api/v1/lookup');
    expect(r2.request.params.get('ref')).toBe('main');
    expect(r2.request.params.get('refType')).toBe('branch');
    r2.flush({});
    await p2;
  });

  it('posts a check request with JSON body, proof when given, and never `force`', async () => {
    const p = api.submitCheck({
      repository: 'github.com/acme-labs/fast-json',
      ref: 'main',
      refType: 'branch',
      proof: { challenge: 'abc', nonce: '42' },
    });
    const req = http.expectOne('/api/v1/check-requests');
    expect(req.request.method).toBe('POST');
    expect(req.request.headers.get('Content-Type')).toBe('application/json');
    expect(req.request.body).toEqual({
      repository: 'github.com/acme-labs/fast-json',
      ref: 'main',
      refType: 'branch',
      proof: { challenge: 'abc', nonce: '42' },
    });
    expect('force' in req.request.body).toBe(false);
    req.flush({ disposition: 'created', request: checkRequest() }, { status: 202, statusText: 'Accepted' });
    expect((await p).disposition).toBe('created');
  });

  it('omits ref, refType and proof for a default-branch request in open mode', async () => {
    const p = api.submitCheck({ repository: 'acme/x', ref: '', refType: 'tag', proof: null });
    const req = http.expectOne('/api/v1/check-requests');
    expect(req.request.body).toEqual({ repository: 'acme/x' });
    req.flush({ disposition: 'created', request: checkRequest() });
    await p;
  });

  it('sends `models` in the given order when non-empty and omits it otherwise', async () => {
    const p1 = api.submitCheck({ repository: 'acme/x', models: ['claude-opus-5-5', 'gpt-5'] });
    const r1 = http.expectOne('/api/v1/check-requests');
    expect(r1.request.body).toEqual({ repository: 'acme/x', models: ['claude-opus-5-5', 'gpt-5'] });
    r1.flush({ disposition: 'created', request: checkRequest() });
    await p1;

    const p2 = api.submitCheck({ repository: 'acme/x', models: [] });
    const r2 = http.expectOne('/api/v1/check-requests');
    expect('models' in r2.request.body).toBe(false);
    r2.flush({ disposition: 'created', request: checkRequest() });
    await p2;
  });

  it('loads the configured review models from /models', async () => {
    const p = api.getModels();
    const req = http.expectOne('/api/v1/models');
    expect(req.request.method).toBe('GET');
    expect(req.request.headers.has('Authorization')).toBe(false);
    req.flush(modelList());
    expect((await p).models.map((m) => m.id)).toEqual(['claude-opus-5-5', 'gpt-5']);
  });

  it('builds report list queries with filters and cursor', async () => {
    const p = api.listReports({
      repository: 'github.com/acme-labs/fast-json',
      verdict: 'unsafe',
      includeSuperseded: true,
      limit: 20,
      cursor: 'abc',
    });
    const req = http.expectOne((r) => r.url === '/api/v1/reports');
    expect(req.request.params.get('repository')).toBe('github.com/acme-labs/fast-json');
    expect(req.request.params.get('verdict')).toBe('unsafe');
    expect(req.request.params.get('includeSuperseded')).toBe('true');
    expect(req.request.params.get('limit')).toBe('20');
    expect(req.request.params.get('cursor')).toBe('abc');
    req.flush({ items: [], nextCursor: null });
    expect(await p).toEqual({ items: [], nextCursor: null });
  });

  it('requests a challenge with an empty POST', async () => {
    const p = api.createChallenge();
    const req = http.expectOne('/api/v1/challenges');
    expect(req.request.method).toBe('POST');
    expect(req.request.body).toBeNull();
    req.flush({ challenge: 'c', algorithm: 'sha256-leading-zero-bits', difficulty: 18, expiresAt: '' });
    await p;
  });

  it('URL-encodes path IDs', async () => {
    const p = api.getCheckRequest('req/../x');
    http.expectOne('/api/v1/check-requests/req%2F..%2Fx').flush(checkRequest());
    await p;
  });

  it('maps problem+json errors to ApiError with code, detail and traceId', async () => {
    const p = api.lookup({ repository: 'github.com/a/b/tree/main' });
    http
      .expectOne((r) => r.url === '/api/v1/lookup')
      .flush(problem('invalid_repository', 400), {
        status: 400,
        statusText: 'Bad Request',
        headers: { 'Content-Type': 'application/problem+json' },
      });
    const err = await p.catch((e: unknown) => e);
    expect(err).toBeInstanceOf(ApiError);
    expect((err as ApiError).kind).toBe('problem');
    expect((err as ApiError).code).toBe('invalid_repository');
    expect((err as ApiError).detail).toBe('detail for invalid_repository');
    expect((err as ApiError).traceId).toBe('trace-123');
  });

  it('treats a non-problem error body (proxy HTML page) as "unexpected"', async () => {
    const p = api.getReport('rpt_X');
    http
      .expectOne('/api/v1/reports/rpt_X')
      .flush('<html><body>502 Bad Gateway</body></html>', {
        status: 502,
        statusText: 'Bad Gateway',
        headers: { 'X-Request-Id': 'proxy-1' },
      });
    const err = (await p.catch((e: unknown) => e)) as ApiError;
    expect(err.kind).toBe('unexpected');
    expect(err.status).toBe(502);
    expect(err.code).toBeNull();
    expect(err.traceId).toBe('proxy-1');
  });

  it('reports network failures as kind "network"', async () => {
    const p = api.getInfo();
    http.expectOne('/api/v1/info').error(new ProgressEvent('error'));
    const err = (await p.catch((e: unknown) => e)) as ApiError;
    expect(err.kind).toBe('network');
    expect(err.status).toBe(0);
  });

  it('retries once after Retry-After on a read-bucket 429 and shows a notice', async () => {
    vi.useFakeTimers();
    const notices = TestBed.inject(NoticeService);
    const p = api.getReport('rpt_X');
    http.expectOne('/api/v1/reports/rpt_X').flush(
      problem('rate_limited', 429, { bucket: 'read', limit: 60, retryAfterSeconds: 7, resetAt: '' }),
      { status: 429, statusText: 'Too Many Requests', headers: { 'Retry-After': '7' } },
    );
    await vi.advanceTimersByTimeAsync(0);
    expect(notices.notices()[0]?.message).toContain('retrying in 7 seconds');
    // Must not retry before Retry-After has elapsed.
    await vi.advanceTimersByTimeAsync(6900);
    http.expectNone('/api/v1/reports/rpt_X');
    await vi.advanceTimersByTimeAsync(200);
    http.expectOne('/api/v1/reports/rpt_X').flush({ id: 'rpt_X' });
    expect(await p).toEqual({ id: 'rpt_X' });
  });

  it('does not retry a second read 429', async () => {
    vi.useFakeTimers();
    const p = api.getReport('rpt_X');
    const fail = () =>
      http.expectOne('/api/v1/reports/rpt_X').flush(
        problem('rate_limited', 429, { bucket: 'read', retryAfterSeconds: 1 }),
        { status: 429, statusText: 'Too Many Requests' },
      );
    fail();
    await vi.advanceTimersByTimeAsync(1100);
    fail();
    const err = (await p.catch((e: unknown) => e)) as ApiError;
    expect(err.isRateLimited).toBe(true);
  });

  it('never retries a checks-bucket 429', async () => {
    const p = api.submitCheck({ repository: 'acme/x' });
    http.expectOne('/api/v1/check-requests').flush(
      problem('rate_limited', 429, { bucket: 'checks', retryAfterSeconds: 3, resetAt: '2026-12-14T00:00:00Z' }),
      { status: 429, statusText: 'Too Many Requests', headers: { 'Retry-After': '3' } },
    );
    const err = (await p.catch((e: unknown) => e)) as ApiError;
    expect(err.bucket).toBe('checks');
    expect(err.resetAt).toBe('2026-12-14T00:00:00Z');
    http.verify();
  });

  it('skips the automatic retry when readRetry is false (pollers)', async () => {
    const p = api.getCheckRequest('req_1', { readRetry: false });
    http.expectOne('/api/v1/check-requests/req_1').flush(
      problem('rate_limited', 429, { bucket: 'read', retryAfterSeconds: 2 }),
      { status: 429, statusText: 'Too Many Requests' },
    );
    const err = (await p.catch((e: unknown) => e)) as ApiError;
    expect(err.retryAfterSeconds).toBe(2);
  });
});

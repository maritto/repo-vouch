import { HttpErrorResponse, HttpHeaders } from '@angular/common/http';
import { problem } from '../../testing/fixtures';
import { ApiError, asProblem, parseRetryAfter } from './api-error';

describe('ApiError', () => {
  it('parses Retry-After as seconds or HTTP-date', () => {
    const now = Date.parse('2026-12-13T10:00:00Z');
    expect(parseRetryAfter(new HttpHeaders({ 'Retry-After': '120' }), now)).toBe(120);
    expect(parseRetryAfter(new HttpHeaders({ 'Retry-After': 'Sun, 13 Dec 2026 10:00:30 GMT' }), now)).toBe(30);
    expect(parseRetryAfter(new HttpHeaders({ 'Retry-After': 'soon' }), now)).toBeNull();
    expect(parseRetryAfter(new HttpHeaders(), now)).toBeNull();
  });

  it('recognises problem documents, also as JSON text', () => {
    expect(asProblem(problem('not_found', 404))?.code).toBe('not_found');
    expect(asProblem(JSON.stringify(problem('queue_full', 503)))?.code).toBe('queue_full');
    expect(asProblem('<html>oops</html>')).toBeNull();
    expect(asProblem({ message: 'no code' })).toBeNull();
    expect(asProblem(null)).toBeNull();
  });

  it('prefers retryAfterSeconds from the body over the header', () => {
    const err = ApiError.fromHttpError(
      new HttpErrorResponse({
        status: 503,
        error: problem('queue_full', 503, { retryAfterSeconds: 30 }),
        headers: new HttpHeaders({ 'Retry-After': '99' }),
      }),
    );
    expect(err.code).toBe('queue_full');
    expect(err.retryAfterSeconds).toBe(30);
  });

  it('falls back to the Retry-After header and X-Request-Id', () => {
    const err = ApiError.fromHttpError(
      new HttpErrorResponse({
        status: 429,
        error: { ...problem('rate_limited', 429), traceId: '' },
        headers: new HttpHeaders({ 'Retry-After': '12', 'X-Request-Id': 'hdr-1' }),
      }),
    );
    expect(err.retryAfterSeconds).toBe(12);
    expect(err.traceId).toBe('hdr-1');
    expect(err.isReadRateLimit).toBe(true);
  });

  it('keeps unknown problem codes (open enum)', () => {
    const err = ApiError.fromHttpError(
      new HttpErrorResponse({ status: 418, error: problem('brand_new_code', 418) }),
    );
    expect(err.kind).toBe('problem');
    expect(err.code).toBe('brand_new_code');
  });
});

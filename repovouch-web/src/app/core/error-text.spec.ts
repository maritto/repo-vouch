import { HttpErrorResponse } from '@angular/common/http';
import { problem, serverInfo } from '../../testing/fixtures';
import { ApiError } from './api-error';
import { describeError } from './error-text';

function err(code: string, status: number, extra = {}): ApiError {
  return ApiError.fromHttpError(new HttpErrorResponse({ status, error: problem(code, status, extra) }));
}

describe('describeError (api-web.md 8.5)', () => {
  it('lists supported hosts for unsupported_host', () => {
    const t = describeError(err('unsupported_host', 422), serverInfo());
    expect(t.details.join(' ')).toContain('GitHub (github.com)');
  });

  it('explains the daily check quota with its reset time and does not offer a retry', () => {
    const t = describeError(err('rate_limited', 429, { bucket: 'checks', resetAt: '2026-12-14T00:00:00Z' }));
    expect(t.message).toContain('The request limit for today is reached. It resets at');
    expect(t.retryable).toBe(false);
  });

  it('shows the detail of unknown_model without offering a retry', () => {
    const t = describeError(err('unknown_model', 400, { detail: "Unknown model 'gpt-5'." }));
    expect(t.message).toBe("Unknown model 'gpt-5'.");
    expect(t.retryable).toBe(false);
  });

  it('shows queue_full with retryAfterSeconds', () => {
    expect(describeError(err('queue_full', 503, { retryAfterSeconds: 30 })).message).toBe(
      'The queue is full. Try again in 30 seconds.',
    );
  });

  it('explains unauthorized (private instance)', () => {
    expect(describeError(err('unauthorized', 401)).message).toBe(
      'This instance requires an API token and has no public website access.',
    );
  });

  it('shows a generic failure with trace ID for 5xx', () => {
    const t = describeError(err('internal_error', 500));
    expect(t.retryable).toBe(true);
    expect(t.traceId).toBe('trace-123');
  });

  it('shows "server unavailable" for non-problem bodies', () => {
    const t = describeError(ApiError.fromHttpError(new HttpErrorResponse({ status: 502, error: '<html/>' })));
    expect(t.title).toBe('Server unavailable');
  });

  it('maps invalid_request field errors', () => {
    const t = describeError(err('invalid_request', 400, { errors: { limit: ['must be 1 to 100'] } }));
    expect(t.details).toEqual(['limit: must be 1 to 100']);
  });
});

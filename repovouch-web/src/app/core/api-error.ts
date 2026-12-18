import { HttpErrorResponse, HttpHeaders } from '@angular/common/http';
import { Problem, ProblemCode } from './models';

/**
 * - `problem`: the server answered with an RFC 9457 problem document (SM 10.3).
 * - `network`: no HTTP response at all (offline, DNS, CORS failure, aborted).
 * - `unexpected`: a non-2xx response whose body is not a problem document, e.g. an HTML
 *   error page from a proxy (api-web.md 6.3: show a generic "server unavailable" message).
 */
export type ApiErrorKind = 'problem' | 'network' | 'unexpected';

export class ApiError extends Error {
  constructor(
    readonly kind: ApiErrorKind,
    readonly status: number,
    readonly problem: Problem | null,
    /** From the problem body (preferred, api-web.md 6.3) or the `Retry-After` header. */
    readonly retryAfterSeconds: number | null,
    /** From the problem body or the `X-Request-Id` header. */
    readonly traceId: string | null,
  ) {
    super(problem?.detail || problem?.title || defaultMessage(kind, status));
    this.name = 'ApiError';
  }

  get code(): ProblemCode | null {
    return this.problem?.code ?? null;
  }

  get detail(): string | null {
    return this.problem?.detail ?? null;
  }

  get bucket(): string | null {
    return this.problem?.bucket ?? null;
  }

  get resetAt(): string | null {
    return this.problem?.resetAt ?? null;
  }

  get isRateLimited(): boolean {
    return this.status === 429 || this.code === 'rate_limited';
  }

  /** `429` for the `read` bucket (or with no bucket given: treated as read). */
  get isReadRateLimit(): boolean {
    return this.isRateLimited && this.bucket !== 'checks';
  }

  get isServerOrNetwork(): boolean {
    return this.kind !== 'problem' || this.status >= 500;
  }

  static fromHttpError(err: unknown): ApiError {
    if (err instanceof ApiError) {
      return err;
    }
    if (!(err instanceof HttpErrorResponse)) {
      return new ApiError('network', 0, null, null, null);
    }
    const headerTrace = err.headers?.get('X-Request-Id') ?? null;
    const headerRetry = parseRetryAfter(err.headers);
    if (err.status === 0) {
      return new ApiError('network', 0, null, null, headerTrace);
    }
    const problem = asProblem(err.error);
    if (!problem) {
      return new ApiError('unexpected', err.status, null, headerRetry, headerTrace);
    }
    const retry =
      typeof problem.retryAfterSeconds === 'number' && problem.retryAfterSeconds >= 0
        ? problem.retryAfterSeconds
        : headerRetry;
    return new ApiError('problem', err.status, problem, retry, problem.traceId || headerTrace);
  }
}

function defaultMessage(kind: ApiErrorKind, status: number): string {
  switch (kind) {
    case 'network':
      return 'The server could not be reached.';
    case 'unexpected':
      return `The server is unavailable (HTTP ${status}).`;
    default:
      return `Request failed (HTTP ${status}).`;
  }
}

/**
 * Accepts a parsed JSON body or a JSON string. Anything that does not look like a problem
 * document (an object with a string `code`) is rejected.
 */
export function asProblem(body: unknown): Problem | null {
  let value = body;
  if (typeof value === 'string') {
    try {
      value = JSON.parse(value);
    } catch {
      return null;
    }
  }
  if (!value || typeof value !== 'object' || Array.isArray(value)) {
    return null;
  }
  const obj = value as Record<string, unknown>;
  if (typeof obj['code'] !== 'string' || obj['code'] === '') {
    return null;
  }
  return {
    type: str(obj['type']) ?? `urn:repovouch:problem:${obj['code']}`,
    title: str(obj['title']) ?? '',
    status: typeof obj['status'] === 'number' ? obj['status'] : 0,
    detail: str(obj['detail']) ?? '',
    instance: str(obj['instance']) ?? '',
    code: obj['code'],
    traceId: str(obj['traceId']) ?? '',
    errors: isErrorsMap(obj['errors']) ? obj['errors'] : null,
    bucket: str(obj['bucket']) ?? undefined,
    limit: typeof obj['limit'] === 'number' ? obj['limit'] : undefined,
    retryAfterSeconds:
      typeof obj['retryAfterSeconds'] === 'number' ? obj['retryAfterSeconds'] : undefined,
    resetAt: str(obj['resetAt']) ?? undefined,
  };
}

function str(v: unknown): string | null {
  return typeof v === 'string' ? v : null;
}

function isErrorsMap(v: unknown): v is Record<string, string[]> {
  return (
    !!v &&
    typeof v === 'object' &&
    !Array.isArray(v) &&
    Object.values(v as object).every((x) => Array.isArray(x))
  );
}

/**
 * `Retry-After` is either delta-seconds or an HTTP-date (RFC 9110 10.2.3).
 * Returns whole seconds, never negative, or null when absent or unparseable.
 */
export function parseRetryAfter(
  headers: HttpHeaders | null | undefined,
  now: number = Date.now(),
): number | null {
  const raw = headers?.get('Retry-After');
  if (raw == null) {
    return null;
  }
  const value = raw.trim();
  if (/^\d+$/.test(value)) {
    return parseInt(value, 10);
  }
  const date = Date.parse(value);
  if (Number.isNaN(date)) {
    return null;
  }
  return Math.max(0, Math.ceil((date - now) / 1000));
}

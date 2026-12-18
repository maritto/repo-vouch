import { ApiError } from './api-error';
import { absoluteTime } from './format';
import { ServerInfo } from './models';

export interface ErrorText {
  title: string;
  message: string;
  /** Extra lines, e.g. validation messages per field. */
  details: string[];
  /** Whether a "Try again" button makes sense. */
  retryable: boolean;
  traceId: string | null;
}

/** Presentation of API errors following api-web.md 8.5 and 5.3. */
export function describeError(e: unknown, info: ServerInfo | null = null): ErrorText {
  const err = ApiError.fromHttpError(e);
  const base = { details: [] as string[], traceId: err.traceId };

  if (err.kind === 'network') {
    return {
      ...base,
      title: 'Server unreachable',
      message: 'The RepoVouch server could not be reached. Check your connection and try again.',
      retryable: true,
    };
  }
  if (err.kind === 'unexpected') {
    return {
      ...base,
      title: 'Server unavailable',
      message: `The server is unavailable right now (HTTP ${err.status}). Please try again later.`,
      retryable: true,
    };
  }

  const detail = err.detail || err.problem?.title || '';
  switch (err.code) {
    case 'invalid_repository':
    case 'invalid_ref':
      return { ...base, title: 'Check your input', message: detail, retryable: false };
    case 'unknown_model':
      // api-web.md 5.3: the model list changed; the selector has been reloaded.
      return {
        ...base,
        title: 'Unknown review model',
        message: detail,
        details: ['The list of review models has changed. Check your selection and try again.'],
        retryable: false,
      };
    case 'unsupported_host': {
      const hosts = info?.supportedHosts.map((h) => `${h.displayName} (${h.host})`).join(', ');
      return {
        ...base,
        title: 'Unsupported host',
        message: detail,
        details: hosts ? [`Supported hosts: ${hosts}.`] : [],
        retryable: false,
      };
    }
    case 'invalid_request': {
      const details = Object.entries(err.problem?.errors ?? {}).flatMap(([field, msgs]) =>
        msgs.map((m) => `${field}: ${m}`),
      );
      return { ...base, title: 'Invalid request', message: detail, details, retryable: false };
    }
    case 'rate_limited':
      if (err.bucket === 'checks') {
        const reset = err.resetAt ? absoluteTime(err.resetAt) : 'the start of the next UTC day';
        return {
          ...base,
          title: 'Daily limit reached',
          message: `The request limit for today is reached. It resets at ${reset}.`,
          retryable: false,
        };
      }
      return {
        ...base,
        title: 'Too many requests',
        message:
          err.retryAfterSeconds != null
            ? `Too many requests. Try again in ${err.retryAfterSeconds} seconds.`
            : 'Too many requests. Please wait a moment and try again.',
        retryable: true,
      };
    case 'queue_full':
      return {
        ...base,
        title: 'Queue full',
        message:
          err.retryAfterSeconds != null
            ? `The queue is full. Try again in ${err.retryAfterSeconds} seconds.`
            : 'The queue is full. Try again later.',
        retryable: true,
      };
    case 'unauthorized':
      return {
        ...base,
        title: 'Access restricted',
        message: 'This instance requires an API token and has no public website access.',
        retryable: false,
      };
    case 'forbidden':
      return { ...base, title: 'Not allowed', message: detail, retryable: false };
    case 'anonymous_submission_disabled':
      return {
        ...base,
        title: 'Check requests disabled',
        message: 'This server only accepts check requests made with an API token.',
        retryable: false,
      };
    case 'challenge_required':
    case 'challenge_invalid':
      return {
        ...base,
        title: 'Verification failed',
        message: 'The anti-abuse check could not be completed. Please try again.',
        retryable: true,
      };
    case 'not_found':
      return { ...base, title: 'Not found', message: detail || 'Not found.', retryable: false };
    default:
      if (err.status >= 500) {
        return {
          ...base,
          title: 'Something went wrong',
          message: detail || 'The server could not complete the request.',
          retryable: true,
        };
      }
      // Unknown open-enum problem code: generic rendering.
      return {
        ...base,
        title: err.problem?.title || 'Request failed',
        message: detail || `The request failed (HTTP ${err.status}).`,
        retryable: false,
      };
  }
}

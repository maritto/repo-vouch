import { signal } from '@angular/core';
import { ApiError } from './api-error';
import { ApiService } from './api.service';
import { CheckRequest, isTerminalStatus } from './models';

export const DEFAULT_POLL_SECONDS = 5;
export const MAX_POLL_SECONDS = 60;
export const MAX_CONSECUTIVE_FAILURES = 5;

export interface PollerOptions {
  onTerminal?: (request: CheckRequest) => void;
  now?: () => number;
}

/**
 * Polls `GET /api/v1/check-requests/{id}` following api-web.md 5.4 and mcp-api.md 7:
 * - waits `pollAfterSeconds` between polls and never polls faster;
 * - pauses while the document is hidden and resumes when it becomes visible, with one
 *   immediate poll (or, if the `pollAfterSeconds` of the last answer has not elapsed yet,
 *   at the earliest allowed moment: our reading of "never poll faster" + "immediate poll");
 * - stops on `completed` or `failed`;
 * - on `429` pauses for `Retry-After` seconds, then resumes;
 * - on network or 5xx errors backs off (5, 10, 20, 40, 60 s) and gives up after
 *   {@link MAX_CONSECUTIVE_FAILURES}; `retryNow()` restarts it (retry button).
 */
export class RequestPoller {
  readonly request = signal<CheckRequest | null>(null);
  readonly error = signal<ApiError | null>(null);
  readonly notFound = signal(false);
  /** Epoch ms until which polling is paused because of a 429. */
  readonly rateLimitedUntil = signal<number | null>(null);
  readonly hiddenPaused = signal(false);
  /** True when automatic polling gave up after repeated failures. */
  readonly gaveUp = signal(false);

  private id: string | null = null;
  private timer: ReturnType<typeof setTimeout> | null = null;
  private nextAllowedAt = 0;
  private failures = 0;
  private destroyed = false;
  private inFlight = false;
  private readonly now: () => number;

  constructor(
    private readonly api: ApiService,
    private readonly doc: Document,
    private readonly opts: PollerOptions = {},
  ) {
    this.now = opts.now ?? (() => Date.now());
    this.doc.addEventListener('visibilitychange', this.onVisibility);
  }

  get finished(): boolean {
    const r = this.request();
    return !!r && isTerminalStatus(r.status);
  }

  /** Starts polling `id`. With a non-terminal `initial` state the first poll waits `pollAfterSeconds`. */
  start(id: string, initial?: CheckRequest | null): void {
    this.clear();
    this.id = id;
    this.failures = 0;
    this.gaveUp.set(false);
    this.error.set(null);
    this.notFound.set(false);
    this.rateLimitedUntil.set(null);
    if (initial && initial.id === id) {
      this.request.set(initial);
      if (isTerminalStatus(initial.status)) {
        this.opts.onTerminal?.(initial);
        return;
      }
      this.schedule(pollDelaySeconds(initial) * 1000);
      return;
    }
    this.request.set(null);
    void this.poll();
  }

  /** Manual retry after polling gave up or failed. Never bypasses a rate-limit pause. */
  retryNow(): void {
    if (this.destroyed || !this.id || this.finished) return;
    this.failures = 0;
    this.gaveUp.set(false);
    const wait = Math.max(0, this.nextAllowedAt - this.now());
    if (wait > 0) {
      this.schedule(wait);
    } else {
      this.clear();
      void this.poll();
    }
  }

  destroy(): void {
    this.destroyed = true;
    this.clear();
    this.doc.removeEventListener('visibilitychange', this.onVisibility);
  }

  private async poll(): Promise<void> {
    if (this.destroyed || !this.id || this.finished || this.inFlight) return;
    if (this.doc.hidden) {
      this.hiddenPaused.set(true);
      return;
    }
    const id = this.id;
    this.inFlight = true;
    try {
      const r = await this.api.getCheckRequest(id, { readRetry: false });
      if (this.destroyed || id !== this.id) return;
      this.request.set(r);
      this.error.set(null);
      this.failures = 0;
      this.rateLimitedUntil.set(null);
      if (isTerminalStatus(r.status)) {
        this.opts.onTerminal?.(r);
        return;
      }
      this.schedule(pollDelaySeconds(r) * 1000);
    } catch (e) {
      if (this.destroyed || id !== this.id) return;
      const err = ApiError.fromHttpError(e);
      if (err.status === 404 || err.code === 'not_found') {
        this.notFound.set(true);
        this.error.set(err);
        return;
      }
      if (err.isRateLimited) {
        const seconds = err.retryAfterSeconds ?? MAX_POLL_SECONDS;
        this.rateLimitedUntil.set(this.now() + seconds * 1000);
        this.schedule(seconds * 1000);
        return;
      }
      this.error.set(err);
      if (!err.isServerOrNetwork) {
        // Unexpected 4xx (e.g. unauthorized): retrying will not help.
        this.gaveUp.set(true);
        return;
      }
      this.failures++;
      if (this.failures >= MAX_CONSECUTIVE_FAILURES) {
        this.gaveUp.set(true);
        return;
      }
      this.schedule(Math.min(MAX_POLL_SECONDS, DEFAULT_POLL_SECONDS * 2 ** (this.failures - 1)) * 1000);
    } finally {
      this.inFlight = false;
    }
  }

  private schedule(ms: number): void {
    this.clear();
    this.nextAllowedAt = this.now() + ms;
    this.timer = setTimeout(() => {
      this.timer = null;
      void this.poll();
    }, ms);
  }

  private clear(): void {
    if (this.timer !== null) {
      clearTimeout(this.timer);
      this.timer = null;
    }
  }

  private readonly onVisibility = (): void => {
    if (this.destroyed || !this.id || this.finished || this.gaveUp() || this.notFound()) return;
    if (this.doc.hidden) {
      this.clear();
      this.hiddenPaused.set(true);
      return;
    }
    if (!this.hiddenPaused() && this.timer !== null) return;
    this.hiddenPaused.set(false);
    const wait = Math.max(0, this.nextAllowedAt - this.now());
    if (wait > 0) {
      this.schedule(wait);
    } else {
      void this.poll();
    }
  };
}

function pollDelaySeconds(r: CheckRequest): number {
  const s = r.pollAfterSeconds;
  if (typeof s !== 'number' || !Number.isFinite(s)) return DEFAULT_POLL_SECONDS;
  return Math.min(MAX_POLL_SECONDS, Math.max(1, s));
}

import { Injectable, computed, inject, signal } from '@angular/core';
import { ApiError } from './api-error';
import { ApiService } from './api.service';
import { AnonymousSubmission, ServerInfo } from './models';

/**
 * `GET /api/v1/info`, fetched once at start and cached for the session (api-web.md 5.1).
 * `refresh()` re-fetches it, e.g. after `anonymous_submission_disabled` (api-web.md 5.3).
 */
@Injectable({ providedIn: 'root' })
export class InfoService {
  private readonly api = inject(ApiService);
  private readonly _info = signal<ServerInfo | null>(null);
  private readonly _error = signal<ApiError | null>(null);
  private pending: Promise<ServerInfo> | null = null;

  readonly info = this._info.asReadonly();
  readonly error = this._error.asReadonly();

  readonly instanceName = computed(() => this._info()?.name || 'RepoVouch');

  /**
   * Effective submission mode. Unknown future modes are treated as `disabled`, the safe choice.
   * `null` while /info is not loaded.
   */
  readonly submissionMode = computed<AnonymousSubmission | null>(() => {
    const mode = this._info()?.access.anonymousSubmission;
    if (mode == null) return null;
    if (mode === 'open') return 'open';
    if (mode === 'proof_of_work') return 'proof_of_work';
    return 'disabled';
  });

  /** Returns the cached info or loads it (concurrent callers share one request). */
  ensure(): Promise<ServerInfo> {
    const cached = this._info();
    if (cached) {
      return Promise.resolve(cached);
    }
    return this.load();
  }

  refresh(): Promise<ServerInfo> {
    this.pending = null;
    return this.load();
  }

  /** Starts loading without waiting; errors are kept in `error()`. */
  preload(): void {
    this.ensure().catch(() => undefined);
  }

  private load(): Promise<ServerInfo> {
    if (!this.pending) {
      this.pending = this.api
        .getInfo()
        .then((info) => {
          this._info.set(info);
          this._error.set(null);
          return info;
        })
        .catch((e: unknown) => {
          this.pending = null;
          const err = ApiError.fromHttpError(e);
          this._error.set(err);
          throw err;
        });
    }
    return this.pending;
  }
}

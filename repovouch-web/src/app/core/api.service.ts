import { HttpClient, HttpHeaders, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, catchError, firstValueFrom, throwError } from 'rxjs';
import { ApiError } from './api-error';
import { ConfigService } from './config.service';
import {
  Challenge,
  CheckRequest,
  ListReportsQuery,
  LookupQuery,
  LookupResult,
  ModelList,
  Page,
  Report,
  ReportSummary,
  ServerInfo,
  SubmitCheckBody,
  SubmitCheckResponse,
} from './models';
import { NoticeService } from './notice.service';

export interface CallOptions {
  /**
   * Retry automatically once after `retryAfterSeconds` when the `read` bucket is exhausted
   * (api-web.md 8.5). Default `true`. Pollers handle 429 themselves and pass `false`.
   */
  readRetry?: boolean;
}

/** Longest wait accepted for the automatic read retry; the read window is 60 seconds. */
export const MAX_AUTO_RETRY_SECONDS = 120;

/**
 * Typed client for `/api/v1`. Anonymous by design (api-web.md 2, 6.3):
 * no Authorization header, no cookies (`credentials: "omit"`), only `Accept` and, on POST,
 * `Content-Type`. Every failure is surfaced as an {@link ApiError}.
 */
@Injectable({ providedIn: 'root' })
export class ApiService {
  private readonly http = inject(HttpClient);
  private readonly config = inject(ConfigService);
  private readonly notices = inject(NoticeService);

  /** mcp-api.md 6.1 */
  getInfo(opts?: CallOptions): Promise<ServerInfo> {
    return this.call(() => this.http.get<ServerInfo>(this.url('/info'), this.options()), opts);
  }

  /** mcp-api.md 6.2 / api-web.md 5.2 */
  lookup(query: LookupQuery, opts?: CallOptions): Promise<LookupResult> {
    let params = new HttpParams().set('repository', query.repository.trim());
    const ref = query.ref?.trim();
    if (ref) {
      params = params.set('ref', ref);
      // refType only when the user explicitly picked one (api-web.md 5.2).
      if (query.refType) {
        params = params.set('refType', query.refType);
      }
    }
    return this.call(
      () => this.http.get<LookupResult>(this.url('/lookup'), { ...this.options(), params }),
      opts,
    );
  }

  /** mcp-api.md 6.3 / api-web.md 5.3. Never sends `force`. */
  submitCheck(body: SubmitCheckBody, opts?: CallOptions): Promise<SubmitCheckResponse> {
    const payload: SubmitCheckBody = { repository: body.repository.trim() };
    const ref = body.ref?.trim();
    if (ref) {
      payload.ref = ref;
      if (body.refType) {
        payload.refType = body.refType;
      }
    }
    if (body.models?.length) {
      payload.models = [...body.models];
    }
    if (body.proof) {
      payload.proof = { challenge: body.proof.challenge, nonce: body.proof.nonce };
    }
    return this.call(
      () =>
        this.http.post<SubmitCheckResponse>(this.url('/check-requests'), payload, {
          ...this.options(),
          headers: new HttpHeaders({
            Accept: 'application/json',
            'Content-Type': 'application/json',
          }),
        }),
      opts,
    );
  }

  /** mcp-api.md 6.4 / api-web.md 5.4 */
  getCheckRequest(requestId: string, opts?: CallOptions): Promise<CheckRequest> {
    return this.call(
      () =>
        this.http.get<CheckRequest>(
          this.url(`/check-requests/${encodeURIComponent(requestId)}`),
          this.options(),
        ),
      opts,
    );
  }

  /** mcp-api.md 6.5 / api-web.md 5.5 */
  getReport(reportId: string, opts?: CallOptions): Promise<Report> {
    return this.call(
      () =>
        this.http.get<Report>(this.url(`/reports/${encodeURIComponent(reportId)}`), this.options()),
      opts,
    );
  }

  /** api-web.md 5.6: recent feed (no repository) or repository history. */
  listReports(query: ListReportsQuery = {}, opts?: CallOptions): Promise<Page<ReportSummary>> {
    let params = new HttpParams();
    if (query.repository?.trim()) {
      params = params.set('repository', query.repository.trim());
    }
    if (query.verdict) {
      params = params.set('verdict', query.verdict);
    }
    if (query.includeSuperseded) {
      params = params.set('includeSuperseded', 'true');
    }
    if (query.limit != null) {
      params = params.set('limit', String(query.limit));
    }
    if (query.cursor) {
      params = params.set('cursor', query.cursor);
    }
    return this.call(
      () => this.http.get<Page<ReportSummary>>(this.url('/reports'), { ...this.options(), params }),
      opts,
    );
  }

  /** mcp-api.md 6.7 / api-web.md 5.8 */
  getModels(opts?: CallOptions): Promise<ModelList> {
    return this.call(() => this.http.get<ModelList>(this.url('/models'), this.options()), opts);
  }

  /** api-web.md 5.7. No body. */
  createChallenge(opts?: CallOptions): Promise<Challenge> {
    return this.call(
      () => this.http.post<Challenge>(this.url('/challenges'), null, this.options()),
      opts,
    );
  }

  // -------------------------------------------------------------------------

  private url(path: string): string {
    return `${this.config.apiBaseUrl}${path}`;
  }

  private options() {
    return {
      headers: new HttpHeaders({ Accept: 'application/json' }),
      withCredentials: false,
      credentials: 'omit' as RequestCredentials,
    };
  }

  private async call<T>(factory: () => Observable<T>, opts?: CallOptions): Promise<T> {
    const once = () =>
      firstValueFrom(
        factory().pipe(catchError((e: unknown) => throwError(() => ApiError.fromHttpError(e)))),
      );
    try {
      return await once();
    } catch (e) {
      const err = ApiError.fromHttpError(e);
      const wait = err.retryAfterSeconds;
      if (
        (opts?.readRetry ?? true) &&
        err.isReadRateLimit &&
        wait != null &&
        wait <= MAX_AUTO_RETRY_SECONDS
      ) {
        this.notices.show(
          `Too many requests, retrying in ${wait} second${wait === 1 ? '' : 's'}.`,
          'warning',
          Math.max(4000, wait * 1000),
        );
        await delay(Math.max(1, wait) * 1000);
        return once();
      }
      throw err;
    }
  }
}

export function delay(ms: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

import { DOCUMENT } from '@angular/common';
import {
  Component,
  DestroyRef,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
} from '@angular/core';
import { RouterLink } from '@angular/router';
import { ApiService } from '../core/api.service';
import { describeRef, refQueryParams, repoRouteCommands } from '../core/format';
import { CheckRequest } from '../core/models';
import { RequestPoller } from '../core/request-poller';
import { ErrorPanel } from './error-panel';
import { TimeText } from './time';
import { VerdictSummary } from './verdict-summary';

/**
 * Live status of a check request (api-web.md 5.4). Used on `/requests/{id}` and inline on the
 * repository page when the lookup returned a `pendingRequest` (api-web.md 8.1).
 */
@Component({
  selector: 'rv-request-status',
  imports: [RouterLink, VerdictSummary, TimeText, ErrorPanel],
  template: `
    @let r = poller.request();
    <section class="card request-status" [class.request-status--compact]="compact()" aria-labelledby="rs-title">
      <h3 class="request-status__title" id="rs-title">
        @if (compact()) { A check of this ref is in progress } @else { Check status }
      </h3>

      @if (poller.notFound()) {
        <p>This check request was not found.</p>
      } @else if (!r) {
        @if (poller.error(); as err) {
          <rv-error-panel [error]="err" (retry)="poller.retryNow()" />
        } @else {
          <p class="muted" role="status">Loading status…</p>
        }
      } @else {
        <p class="status-line" role="status" aria-live="polite">
          <span [class]="'status-dot status-dot--' + r.status" aria-hidden="true"></span>
          <strong>{{ statusText() }}</strong>
        </p>
        @if ((r.status === 'queued' || r.status === 'running') && r.models.length > 1) {
          <p class="request-status__models small">
            Reviewed independently by {{ r.models.length }} models: {{ r.models.join(', ') }}.
            The verdict will be their majority vote.
          </p>
        }

        @if (r.status === 'completed' && r.report; as rep) {
          <rv-verdict-summary [report]="rep" size="lg" />
          <p>
            This verdict applies to commit <code class="sha">{{ rep.commitSha }}</code>.
          </p>
          <p><a class="btn btn--primary" [routerLink]="['/reports', rep.id]">View full report</a></p>
        }

        @if (r.status === 'failed' && r.failure; as fail) {
          <div class="callout callout--neutral">
            <p class="callout__title">The check could not be completed</p>
            <p>{{ fail.message }}</p>
            @if (fail.code === 'review_declined') {
              <p>The AI reviewer declined to review this repository. This is not a verdict.</p>
            }
            <p class="muted small">Reason code: <code>{{ fail.code }}</code></p>
            @if (fail.retryable) {
              <p>
                This may succeed later.
                <a [routerLink]="repoLink()" [queryParams]="refParams()">Go to the repository page to request a new check</a>.
              </p>
            }
          </div>
        }

        @if (!compact() || r.status === 'completed' || r.status === 'failed') {
          <dl class="meta">
            <div><dt>Repository</dt><dd><a [routerLink]="repoLink()">{{ r.repository.slug }}</a></dd></div>
            <div><dt>Ref</dt><dd>{{ refText() }}</dd></div>
            @if (r.resolvedCommitSha) {
              <div><dt>Commit</dt><dd><code class="sha">{{ r.resolvedCommitSha }}</code></dd></div>
            }
            <div><dt>Requested</dt><dd><rv-time [value]="r.createdAt" /></dd></div>
            @if (r.startedAt) {
              <div><dt>Started</dt><dd><rv-time [value]="r.startedAt" /></dd></div>
            }
            @if (r.finishedAt) {
              <div><dt>Finished</dt><dd><rv-time [value]="r.finishedAt" /></dd></div>
            }
          </dl>
        }

        @if (!poller.finished) {
          @if (rateLimitSeconds(); as s) {
            <p class="muted small">Too many requests: status updates resume in about {{ s }} seconds.</p>
          }
          @if (poller.hiddenPaused()) {
            <p class="muted small">Updates are paused while this tab is in the background.</p>
          }
          @if (poller.error(); as err) {
            @if (poller.gaveUp()) {
              <rv-error-panel [error]="err" (retry)="poller.retryNow()" />
            } @else {
              <p class="muted small">Could not refresh the status; retrying automatically.</p>
            }
          }
          @if (compact()) {
            <p class="small"><a [routerLink]="['/requests', r.id]">Open the status page</a> (shareable link)</p>
          } @else {
            <p class="muted small">This page updates automatically. You can share its link or come back later.</p>
          }
        }
      }
    </section>
  `,
})
export class RequestStatusView {
  private readonly api = inject(ApiService);
  private readonly doc = inject(DOCUMENT);

  readonly requestId = input.required<string>();
  readonly initial = input<CheckRequest | null>(null);
  readonly compact = input(false);
  /** Emitted once the request reaches `completed` or `failed`. */
  readonly terminal = output<CheckRequest>();

  protected readonly poller = new RequestPoller(this.api, this.doc, {
    onTerminal: (r) => this.terminal.emit(r),
  });

  private readonly tick = signal(Date.now());

  protected readonly statusText = computed(() => {
    const r = this.poller.request();
    if (!r) return '';
    switch (r.status) {
      case 'queued':
        return r.queuePosition != null ? `Queued (position ${r.queuePosition})` : 'Queued';
      case 'running':
        return 'Running: resolving the ref and reviewing the code';
      case 'completed':
        return 'Completed';
      case 'failed':
        return 'Failed';
      default:
        return String(r.status);
    }
  });

  protected readonly refText = computed(() => describeRef(this.poller.request()?.ref));
  protected readonly repoLink = computed(() => repoRouteCommands(this.poller.request()?.repository.slug ?? ''));
  protected readonly refParams = computed(() => {
    const r = this.poller.request();
    return r ? refQueryParams(r.ref) : {};
  });
  protected readonly rateLimitSeconds = computed(() => {
    const until = this.poller.rateLimitedUntil();
    if (until == null) return null;
    const s = Math.ceil((until - this.tick()) / 1000);
    return s > 0 ? s : null;
  });

  constructor() {
    effect(() => {
      const id = this.requestId();
      const initial = untracked(() => this.initial());
      untracked(() => this.poller.start(id, initial));
    });
    const timer = setInterval(() => this.tick.set(Date.now()), 1000);
    inject(DestroyRef).onDestroy(() => {
      clearInterval(timer);
      this.poller.destroy();
    });
  }
}

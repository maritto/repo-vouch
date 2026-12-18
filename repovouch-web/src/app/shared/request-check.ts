import { Component, DestroyRef, computed, effect, inject, input, signal } from '@angular/core';
import { Router } from '@angular/router';
import { ApiError } from '../core/api-error';
import {
  CheckSubmissionService,
  SubmissionDisabledError,
  SubmissionPhase,
  SubmitTarget,
} from '../core/check-submission.service';
import { contactLabel, safeContactUrl } from '../core/format';
import { InfoService } from '../core/info.service';
import { PowAbortedError, UnsupportedChallengeError } from '../core/pow/pow.service';
import { expectedHashes } from '../core/pow/pow-solver';
import { ReviewModelsService } from '../core/review-models.service';
import { ErrorPanel } from './error-panel';

/** Router navigation state used to hand the fresh `SubmitCheckResponse` to the status page. */
export const REQUEST_STATE_KEY = 'rvRequest';

/**
 * The "Request check" action (api-web.md 5.3, 8.2). Submits exactly the repository, ref and
 * refType of the lookup on screen. The caller decides visibility via `canRequestCheck`; this
 * component handles `review.available`, the submission mode (open / proof of work / disabled)
 * and errors.
 */
@Component({
  selector: 'rv-request-check',
  imports: [ErrorPanel],
  template: `
    @if (unavailable()) {
      <p class="callout callout--neutral">This instance cannot run new checks at the moment.</p>
    } @else if (disabled()) {
      <div class="callout callout--neutral">
        <p class="callout__title">Check requests are not available on this website</p>
        <p>
          This instance accepts check requests only through the RepoVouch MCP server or the API,
          with a token issued by the operator.
          @if (contactUrl(); as url) {
            To ask for a token, contact the operator:
            <a [href]="url" rel="noopener noreferrer nofollow">{{ contactText() }}</a>.
          }
        </p>
      </div>
    } @else {
      <div class="request-action">
        @if (models().length > 1) {
          <fieldset class="model-select" [disabled]="busy()">
            <legend>Review models</legend>
            @for (m of models(); track m.id) {
              <label class="model-select__option">
                <input
                  type="checkbox"
                  [value]="m.id"
                  [checked]="isSelected(m.id)"
                  [disabled]="isSelected(m.id) && selectedIds().length === 1"
                  (change)="toggle(m.id)"
                />
                {{ m.id }}@if (m.model !== m.id) { ({{ m.model }})}
              </label>
            }
            <p class="muted small">
              Each selected model reviews the code independently; the verdict is their majority vote.
              Each model counts as one check against the daily limit.
            </p>
          </fieldset>
        }
        <button
          type="button"
          class="btn btn--primary"
          (click)="submit()"
          [disabled]="busy() || !info.info()"
          [attr.aria-describedby]="'rc-note-' + uid"
        >
          {{ busy() ? 'Requesting…' : label() }}
        </button>
        @if (busy()) {
          <p class="small" role="status" aria-live="polite">{{ phaseText() }}</p>
          @if (phase() === 'solving') {
            <progress [value]="progress()" max="1" aria-label="Anti-abuse check progress"></progress>
            <button type="button" class="btn btn--link" (click)="cancel()">Cancel</button>
          }
        }
        <p class="muted small" [id]="'rc-note-' + uid">
          Every check is public: anyone can see the result, and it appears in the list of recent checks.
          @if (info.info()?.access?.anonymousSubmission === 'proof_of_work') {
            Your browser solves a small computation puzzle first to prevent automated abuse.
          }
        </p>
        @if (error(); as err) {
          <rv-error-panel [error]="err" [showRetry]="false" />
          @if (quotaWithSeveralModels()) {
            <p class="muted small">Each selected model counts as one check.</p>
          }
        }
      </div>
    }
  `,
})
export class RequestCheckAction {
  protected readonly info = inject(InfoService);
  private readonly submission = inject(CheckSubmissionService);
  private readonly router = inject(Router);
  private readonly reviewModels = inject(ReviewModelsService);

  readonly target = input.required<SubmitTarget>();
  readonly label = input('Request check');

  private static nextUid = 1;
  protected readonly uid = RequestCheckAction.nextUid++;

  protected readonly busy = signal(false);
  protected readonly phase = signal<SubmissionPhase | null>(null);
  protected readonly hashes = signal(0);
  protected readonly difficulty = signal(0);
  protected readonly error = signal<unknown>(null);
  private readonly forcedDisabled = signal(false);
  private readonly forcedUnavailable = signal(false);
  private abort: AbortController | null = null;
  /** Explicit selection; `null` means "only the default model" (api-web.md 8.2). */
  private readonly selection = signal<string[] | null>(null);
  /** Number of models selected when the last submission failed. */
  private readonly failedWithModels = signal(0);

  protected readonly models = this.reviewModels.models;
  private readonly defaultId = computed(() => this.models().find((m) => m.isDefault)?.id ?? null);
  /** Selected model IDs in list order. */
  protected readonly selectedIds = computed(() => {
    const chosen = this.selection() ?? (this.defaultId() ? [this.defaultId()!] : []);
    return this.models()
      .map((m) => m.id)
      .filter((id) => chosen.includes(id));
  });
  /** `models` to submit: omitted when there is no selector or only the default is selected. */
  private readonly modelsToSend = computed<string[] | null>(() => {
    if (this.models().length <= 1) return null;
    const ids = this.selectedIds();
    if (ids.length === 0) return null;
    if (ids.length === 1 && ids[0] === this.defaultId()) return null;
    return ids;
  });
  protected readonly quotaWithSeveralModels = computed(() => {
    const err = this.error();
    return (
      this.failedWithModels() > 1 &&
      err instanceof ApiError &&
      err.code === 'rate_limited' &&
      err.bucket === 'checks'
    );
  });

  protected readonly unavailable = computed(
    () => this.forcedUnavailable() || this.info.info()?.review.available === false,
  );
  protected readonly disabled = computed(
    () => this.forcedDisabled() || this.info.submissionMode() === 'disabled',
  );
  protected readonly contactUrl = computed(() => safeContactUrl(this.info.info()?.operatorContact));
  protected readonly contactText = computed(() => {
    const url = this.contactUrl();
    return url ? contactLabel(url) : '';
  });

  /** Probability that a solution has been found by now; a smooth, honest progress estimate. */
  protected readonly progress = computed(() => {
    const d = this.difficulty();
    if (!d) return 0;
    return Math.min(0.99, 1 - Math.exp(-this.hashes() / expectedHashes(d)));
  });

  protected readonly phaseText = computed(() => {
    switch (this.phase()) {
      case 'challenge':
        return 'Preparing the anti-abuse check…';
      case 'solving':
        return `Solving the anti-abuse puzzle (${this.hashes().toLocaleString()} hashes so far)…`;
      case 'submitting':
        return 'Sending the request…';
      default:
        return 'Working…';
    }
  });

  constructor() {
    inject(DestroyRef).onDestroy(() => this.abort?.abort());
    // api-web.md 5.8: load the model list when the action is first shown.
    effect(() => {
      if (!this.unavailable() && !this.disabled()) {
        void this.reviewModels.ensure();
      }
    });
  }

  protected isSelected(id: string): boolean {
    return this.selectedIds().includes(id);
  }

  /** Toggles one model; the last checked model cannot be unchecked (api-web.md 8.2). */
  protected toggle(id: string): void {
    const current = this.selectedIds();
    if (current.includes(id)) {
      if (current.length > 1) this.selection.set(current.filter((x) => x !== id));
    } else {
      this.selection.set([...current, id]);
    }
  }

  protected async submit(): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.error.set(null);
    this.hashes.set(0);
    this.abort = new AbortController();
    const models = this.modelsToSend();
    this.failedWithModels.set(0);
    try {
      const target = models ? { ...this.target(), models } : this.target();
      const res = await this.submission.submit(target, {
        signal: this.abort.signal,
        onPhase: (p) => this.phase.set(p),
        onProgress: (h, d) => {
          this.hashes.set(h);
          this.difficulty.set(d);
        },
      });
      await this.router.navigate(['/requests', res.request.id], {
        state: { [REQUEST_STATE_KEY]: res },
      });
    } catch (e) {
      if (e instanceof PowAbortedError) {
        // User cancelled; nothing to show.
      } else if (e instanceof SubmissionDisabledError || e instanceof UnsupportedChallengeError) {
        // api-web.md 3.3: an unknown algorithm is handled like the "disabled" mode.
        this.forcedDisabled.set(true);
      } else if (e instanceof ApiError && e.code === 'checks_unavailable') {
        // api-web.md 5.3: /info was refreshed by the service; do not retry.
        this.forcedUnavailable.set(true);
      } else {
        if (e instanceof ApiError && e.code === 'unknown_model') {
          // api-web.md 5.3: the model list was reloaded by the service; start from the default.
          this.selection.set(null);
        }
        this.failedWithModels.set(models?.length ?? 1);
        this.error.set(e);
      }
    } finally {
      this.busy.set(false);
      this.phase.set(null);
      this.abort = null;
    }
  }

  protected cancel(): void {
    this.abort?.abort();
  }
}

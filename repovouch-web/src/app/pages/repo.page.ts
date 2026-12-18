import { Component, computed, effect, inject, input, signal, untracked, viewChild } from '@angular/core';
import { Router } from '@angular/router';
import { ApiService } from '../core/api.service';
import { SubmitTarget } from '../core/check-submission.service';
import { safeHttpUrl } from '../core/format';
import { InfoService } from '../core/info.service';
import { InputRefType, LookupResult } from '../core/models';
import { ErrorPanel } from '../shared/error-panel';
import { LookupResultView } from '../shared/lookup-result';
import { ReportList } from '../shared/report-list';
import { LOOKUP_STATE_KEY, LookupState, SearchForm } from '../shared/search-form';
import { TimeText } from '../shared/time';

/**
 * `/repo/{slug}?ref=&refType=` (api-web.md 7): lookup result plus history.
 * Whatever follows `/repo/` is sent to the API as `repository`, unvalidated.
 */
@Component({
  selector: 'rv-repo-page',
  imports: [LookupResultView, ReportList, SearchForm, ErrorPanel, TimeText],
  template: `
    <header class="page-head">
      <p class="eyebrow">Repository</p>
      <h1 class="break">{{ result()?.repository?.slug ?? slug() }}</h1>
      @if (result(); as r) {
        <p class="muted small">
          @if (hostUrl(); as url) {
            <a [href]="url" target="_blank" rel="noopener noreferrer nofollow">Open on {{ hostName() }}</a> ·
          }
          @if (r.repository.defaultBranch) {
            Default branch <code>{{ r.repository.defaultBranch }}</code> ·
          }
          Answer as of <rv-time [value]="r.evaluatedAt" />
        </p>
      }
    </header>

    @if (loading() && !result()) {
      <p class="muted" role="status">Looking up…</p>
    }
    @if (error(); as err) {
      <rv-error-panel [error]="err" (retry)="load()" />
    }
    @if (result(); as r) {
      <rv-lookup-result [result]="r" [target]="target()" (pendingFinished)="onPendingFinished()" />
    }

    <section class="section" aria-labelledby="other-ref-title">
      <h2 id="other-ref-title">Look up another branch, tag or commit</h2>
      <rv-search-form [initialRepository]="slug()" [initialRef]="ref() ?? ''" [initialRefType]="refType() ?? ''" />
    </section>

    <section class="section" aria-labelledby="history-title">
      <h2 id="history-title">History of checks</h2>
      <p class="muted small">All completed checks of this repository, newest first. Each belongs to one commit.</p>
      <rv-report-list [repository]="slug()" emptyText="No checks of this repository have completed yet." />
    </section>
  `,
})
export class RepoPage {
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  private readonly info = inject(InfoService);

  /** Route parameter: all segments after `/repo/` joined with `/`. */
  readonly slug = input.required<string>();
  readonly ref = input<string | undefined>();
  readonly refType = input<string | undefined>();

  protected readonly result = signal<LookupResult | null>(null);
  protected readonly loading = signal(false);
  protected readonly error = signal<unknown>(null);
  private readonly history = viewChild(ReportList);
  private generation = 0;

  protected readonly target = computed<SubmitTarget>(() => ({
    repository: this.slug(),
    ref: this.ref()?.trim() || null,
    // Passed as given (the API validates); only meaningful together with a ref.
    refType: this.ref()?.trim() ? ((this.refType()?.trim() || null) as InputRefType | null) : null,
  }));

  protected readonly hostUrl = computed(() => safeHttpUrl(this.result()?.repository.url));
  protected readonly hostName = computed(() => {
    const host = this.result()?.repository.host;
    return this.info.info()?.supportedHosts.find((h) => h.host === host)?.displayName ?? host ?? 'host';
  });

  constructor() {
    effect(() => {
      const t = this.target();
      untracked(() => this.load(t));
    });
  }

  load(t: SubmitTarget = this.target(), keepCurrent = false): void {
    const gen = ++this.generation;
    if (!keepCurrent) this.result.set(null);
    const fromNav = this.navigationState(t);
    if (fromNav) {
      this.result.set(fromNav);
      this.error.set(null);
      return;
    }
    this.loading.set(true);
    this.error.set(null);
    this.api
      .lookup({ repository: t.repository, ref: t.ref, refType: t.refType })
      .then((r) => {
        if (gen === this.generation) this.result.set(r);
      })
      .catch((e: unknown) => {
        if (gen !== this.generation) return;
        this.result.set(null);
        this.error.set(e);
      })
      .finally(() => {
        if (gen === this.generation) this.loading.set(false);
      });
  }

  protected onPendingFinished(): void {
    this.load(this.target(), true);
    this.history()?.reload();
  }

  /** Reuses the lookup the search form just made, if this navigation carries it. */
  private navigationState(t: SubmitTarget): LookupResult | null {
    const state = this.router.currentNavigation()?.extras.state?.[LOOKUP_STATE_KEY] as
      | LookupState
      | undefined;
    if (!state?.result) return null;
    const same =
      state.repository.toLowerCase() === t.repository.toLowerCase() &&
      (state.ref ?? null) === (t.ref ?? null) &&
      (state.refType ?? null) === (t.refType ?? null);
    return same ? state.result : null;
  }
}

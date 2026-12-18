import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { ApiService } from '../core/api.service';
import { InfoService } from '../core/info.service';
import { ReportSummary, VERDICTS, Verdict } from '../core/models';
import { VERDICT_META } from '../core/format';
import { ErrorPanel } from './error-panel';
import { ReportSummaryCard } from './report-summary-card';

/**
 * Cursor-paginated list of report summaries (api-web.md 5.6): the public feed of recent
 * checks (no `repository`) or the history of one repository.
 */
@Component({
  selector: 'rv-report-list',
  imports: [ReportSummaryCard, ErrorPanel],
  template: `
    <div class="list-controls">
      <label class="inline-field">
        <span>Verdict</span>
        <select [value]="verdict()" (change)="setVerdict($event)">
          <option value="">All</option>
          @for (v of verdicts; track v) {
            <option [value]="v">{{ label(v) }}</option>
          }
        </select>
      </label>
      @if (repository()) {
        <label class="inline-field">
          <input type="checkbox" [checked]="includeSuperseded()" (change)="setSuperseded($event)" />
          <span>Include older reports of re-checked commits</span>
        </label>
      }
    </div>

    @if (items().length) {
      <ul class="report-list" [attr.aria-busy]="loading()">
        @for (r of items(); track r.id) {
          <li><rv-report-summary-card [report]="r" [showRepository]="!repository()" /></li>
        }
      </ul>
    } @else if (!loading() && !error()) {
      <p class="muted">{{ emptyText() }}</p>
    }

    @if (error(); as err) {
      <rv-error-panel [error]="err" (retry)="loadMore()" />
    }
    @if (loading()) {
      <p class="muted" role="status">Loading…</p>
    } @else if (nextCursor() && !error()) {
      <button type="button" class="btn btn--secondary" (click)="loadMore()">Load more</button>
    }
  `,
})
export class ReportList {
  private readonly api = inject(ApiService);
  private readonly info = inject(InfoService);

  /** Restrict to one repository (history) or null for the public feed. */
  readonly repository = input<string | null>(null);
  readonly pageSize = input(20);
  readonly emptyText = input('No reports yet.');

  protected readonly verdicts = VERDICTS;
  protected readonly verdict = signal<Verdict | ''>('');
  protected readonly includeSuperseded = signal(false);
  protected readonly items = signal<ReportSummary[]>([]);
  protected readonly nextCursor = signal<string | null>(null);
  protected readonly loading = signal(false);
  protected readonly error = signal<unknown>(null);
  private generation = 0;

  private readonly limit = computed(() => {
    const max = this.info.info()?.limits.maxPageSize ?? 100;
    return Math.max(1, Math.min(this.pageSize(), max));
  });

  constructor() {
    effect(() => {
      // Restart when the repository or a filter changes. Filters are repeated on every page (SM 10.5).
      this.repository();
      this.verdict();
      this.includeSuperseded();
      untracked(() => this.reset());
    });
  }

  /** Reloads the first page (e.g. after a check completed). */
  reload(): void {
    this.reset();
  }

  protected label(v: Verdict): string {
    return VERDICT_META[v].label;
  }

  protected setVerdict(ev: Event): void {
    const v = (ev.target as HTMLSelectElement).value;
    this.verdict.set((VERDICTS as readonly string[]).includes(v) ? (v as Verdict) : '');
  }

  protected setSuperseded(ev: Event): void {
    this.includeSuperseded.set((ev.target as HTMLInputElement).checked);
  }

  private reset(): void {
    this.generation++;
    this.items.set([]);
    this.nextCursor.set(null);
    this.error.set(null);
    this.loading.set(false);
    void this.fetch(null);
  }

  protected loadMore(): void {
    if (this.loading()) return;
    void this.fetch(this.nextCursor());
  }

  private async fetch(cursor: string | null): Promise<void> {
    const gen = this.generation;
    this.loading.set(true);
    this.error.set(null);
    try {
      const page = await this.api.listReports({
        repository: this.repository(),
        verdict: this.verdict() || null,
        includeSuperseded: this.repository() ? this.includeSuperseded() : false,
        limit: this.limit(),
        cursor,
      });
      if (gen !== this.generation) return;
      this.items.update((list) => (cursor ? [...list, ...page.items] : page.items));
      this.nextCursor.set(page.nextCursor);
    } catch (e) {
      if (gen !== this.generation) return;
      this.error.set(e);
    } finally {
      if (gen === this.generation) this.loading.set(false);
    }
  }
}

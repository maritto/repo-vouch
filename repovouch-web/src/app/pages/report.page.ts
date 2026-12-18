import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { RouterLink } from '@angular/router';
import { ApiError } from '../core/api-error';
import { ApiService } from '../core/api.service';
import { repoRouteCommands } from '../core/format';
import { Report } from '../core/models';
import { ErrorPanel } from '../shared/error-panel';
import { ReportDetails } from '../shared/report-details';
import { TimeText } from '../shared/time';
import { VerdictSummary } from '../shared/verdict-summary';

/**
 * `/reports/{reportId}` (api-web.md 5.5, 8.4): big verdict and summary, then reasons, coverage
 * with the skipped files, and provenance.
 */
@Component({
  selector: 'rv-report-page',
  imports: [RouterLink, TimeText, ErrorPanel, VerdictSummary, ReportDetails],
  template: `
    @if (notFound()) {
      <section class="page-head">
        <h1>Report not found</h1>
        <p>There is no report with the ID <code>{{ id() }}</code> on this instance.</p>
        <p><a routerLink="/">Back to the start page</a></p>
      </section>
    } @else if (error(); as err) {
      <h1>Report</h1>
      <rv-error-panel [error]="err" (retry)="load(id())" />
    } @else if (!report()) {
      <p class="muted" role="status">Loading report…</p>
    } @else {
      @let r = report()!;
      <header class="page-head">
        <p class="eyebrow">Report <code>{{ r.id }}</code></p>
        <h1 class="break"><a [routerLink]="repoLink()">{{ r.repository.slug }}</a></h1>
        <p class="muted small break">
          Commit <code class="sha">{{ r.commitSha }}</code>
          @if (r.commitDate) { from <rv-time [value]="r.commitDate" mode="absolute" /> }
          @for (ref of r.refs; track ref.type + ref.name) {
            · {{ ref.type }} <code>{{ ref.name }}</code> (observed <rv-time [value]="ref.observedAt" mode="relative" />)
          }
        </p>
      </header>

      <rv-verdict-summary [report]="r" size="lg" />
      <rv-report-details [report]="r" [showSkipped]="true" />
    }
  `,
})
export class ReportPage {
  private readonly api = inject(ApiService);

  readonly id = input.required<string>();

  protected readonly report = signal<Report | null>(null);
  protected readonly error = signal<unknown>(null);
  protected readonly notFound = signal(false);
  private generation = 0;

  protected readonly repoLink = computed(() => repoRouteCommands(this.report()?.repository.slug ?? ''));

  constructor() {
    effect(() => {
      const id = this.id();
      untracked(() => this.load(id));
    });
  }

  load(id: string): void {
    const gen = ++this.generation;
    this.report.set(null);
    this.error.set(null);
    this.notFound.set(false);
    this.api
      .getReport(id)
      .then((r) => {
        if (gen === this.generation) this.report.set(r);
      })
      .catch((e: unknown) => {
        if (gen !== this.generation) return;
        const err = ApiError.fromHttpError(e);
        if (err.status === 404) this.notFound.set(true);
        else this.error.set(err);
      });
  }
}

import { Component, computed, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { commitLookupParams, isOutdated, repoRouteCommands, shortSha } from '../core/format';
import { InfoService } from '../core/info.service';
import { ReportSummary } from '../core/models';
import { TimeText } from './time';
import { VerdictSummary } from './verdict-summary';

/**
 * Compact view of a `ReportSummary` (SM 7.4). Used in feeds, history and the
 * "What we know about this repository" block, where `heading` says which commit and ref
 * the entry is about.
 */
@Component({
  selector: 'rv-report-summary-card',
  imports: [RouterLink, TimeText, VerdictSummary],
  template: `
    @let r = report();
    <article class="card report-card">
      @if (heading()) {
        <p class="report-card__heading">{{ heading() }}</p>
      }
      @if (showRepository()) {
        <p class="report-card__repo">
          <a [routerLink]="repoLink()">{{ r.repository.slug }}</a>
        </p>
      }
      <rv-verdict-summary [report]="r" />
      <dl class="meta">
        <div>
          <dt>Commit</dt>
          <dd><code [attr.title]="r.commitSha">{{ sha() }}</code></dd>
        </div>
        @if (r.refs.length) {
          <div>
            <dt>Pointed to by</dt>
            <dd>
              @for (ref of r.refs; track ref.type + ref.name; let last = $last) {
                <span>{{ ref.type }} <code>{{ ref.name }}</code> (observed <rv-time [value]="ref.observedAt" mode="relative" />)</span>@if (!last) {<span>, </span>}
              }
            </dd>
          </div>
        }
        <div>
          <dt>Checked</dt>
          <dd>
            <rv-time [value]="r.completedAt" />
            @if (outdated()) { <span class="tag tag--muted">Outdated</span> }
          </dd>
        </div>
      </dl>
      <p class="report-card__actions">
        <a class="btn btn--link" [routerLink]="['/reports', r.id]">View report<span class="visually-hidden"> for commit {{ sha() }}</span></a>
        @if (outdated()) {
          <a class="btn btn--link" [routerLink]="repoLink()" [queryParams]="commitParams()">Look up this commit again</a>
        }
      </p>
    </article>
  `,
})
export class ReportSummaryCard {
  private readonly info = inject(InfoService);
  readonly report = input.required<ReportSummary>();
  readonly heading = input<string | null>(null);
  readonly showRepository = input(false);

  protected readonly sha = computed(() => shortSha(this.report().commitSha));
  protected readonly outdated = computed(() => isOutdated(this.report(), this.info.info()));
  protected readonly repoLink = computed(() => repoRouteCommands(this.report().repository.slug));
  protected readonly commitParams = computed(() => commitLookupParams(this.report().commitSha));
}

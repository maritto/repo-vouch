import { Component, computed, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { commitLookupParams, isOutdated, repoRouteCommands, skipReasonLabel } from '../core/format';
import { InfoService } from '../core/info.service';
import { Report, SkippedPath } from '../core/models';
import { ReasonList } from './reason-list';
import { TimeText } from './time';
import { VerdictBadge } from './verdict-badge';

interface SkipGroup {
  label: string;
  entries: SkippedPath[];
}

/**
 * The body of a full report (api-web.md 8.4), shown on the lookup result and the report page:
 * reasons with file links, the coverage note (plus the skipped list on the report page), the
 * per-model reviews when several models voted, and provenance. Reason `title` and `explanation` and all paths are untrusted and rendered as plain
 * text; only http(s) `url` values become links (api-web.md 8.3).
 */
@Component({
  selector: 'rv-report-details',
  imports: [RouterLink, TimeText, VerdictBadge, ReasonList],
  template: `
    @let r = report();
    @if (r.reasons.length) {
      <section class="report-block" aria-labelledby="reasons-title">
        <h2 id="reasons-title">Reasons</h2>
        <rv-reason-list [reasons]="r.reasons" />
      </section>
    }

    <section class="report-block" aria-labelledby="coverage-title">
      <h2 id="coverage-title">Coverage</h2>
      <p class="coverage-note">
        {{ r.coverage.filesReviewed }} files reviewed, {{ r.coverage.filesSkipped }} skipped.
      </p>
      @if (showSkipped() && skipGroups().length) {
        @for (g of skipGroups(); track g.label) {
          <h3>Skipped: {{ g.label }}</h3>
          <ul class="skipped">
            @for (s of g.entries; track $index) {
              <li><code>{{ s.path }}</code>@if (s.files > 1) { <span class="muted"> ({{ s.files }} files)</span> }</li>
            }
          </ul>
        }
        @if (listedSkipped() < r.coverage.filesSkipped) {
          <p class="muted small">
            The list shows {{ listedSkipped() }} of {{ r.coverage.filesSkipped }} skipped files.
          </p>
        }
      }
    </section>

    @if (r.reviews.length > 1) {
      <section class="report-block" aria-labelledby="model-reviews-title">
        <h2 id="model-reviews-title">Model reviews</h2>
        <p class="muted">
          The verdict above is the majority vote of these {{ r.reviews.length }} reviews; a tie goes to
          the more severe verdict. Each model reviewed the code independently.
        </p>
        @for (mr of r.reviews; track mr.id) {
          <article class="model-review">
            <h3 class="model-review__head">
              <span>{{ mr.modelId }}@if (mr.model && mr.model !== mr.modelId) { ({{ mr.model }})}</span>
              @if (mr.status === 'completed' && mr.verdict) {
                <rv-verdict-badge [verdict]="mr.verdict" />
              }
            </h3>
            @if (mr.status === 'completed') {
              <p class="model-review__summary">{{ mr.summary }}</p>
              @if (mr.coverage?.status === 'partial') {
                <p><span class="tag tag--warn">Partial review: some source files were not reviewed</span></p>
              }
              @if (mr.reasons.length) {
                <rv-reason-list [reasons]="mr.reasons" [nested]="true" />
              }
            } @else {
              <p class="model-review__failed">This model did not produce a verdict.</p>
              @if (mr.failure; as f) {
                <p class="muted">{{ f.message }}</p>
              }
            }
          </article>
        }
      </section>
    }

    <p class="provenance muted small">
      Reviewed by {{ r.model }} (engine {{ r.engineVersion }}) on <rv-time [value]="r.completedAt" mode="absolute" />.
      @if (r.reviews.length > 1) {
        The summary and reasons above are from this model's review; every model's own review is listed under "Model reviews".
      }
    </p>
    @if (outdated()) {
      <p class="callout callout--neutral">
        <strong>Outdated report.</strong>
        @if (!r.isLatest) { A newer report exists for this commit. }
        @if (engineDiffers()) {
          It was made with engine {{ r.engineVersion }}; this instance now runs {{ info.info()?.engineVersion }}.
        }
        <a [routerLink]="repoLink()" [queryParams]="commitParams()">Look up this commit again</a>.
      </p>
    }
  `,
})
export class ReportDetails {
  protected readonly info = inject(InfoService);

  readonly report = input.required<Report>();
  /** The report page lists `skipped`; the lookup result only shows the coverage note. */
  readonly showSkipped = input(false);

  protected readonly outdated = computed(() => isOutdated(this.report(), this.info.info()));
  protected readonly engineDiffers = computed(() => {
    const i = this.info.info();
    return !!i && i.engineVersion !== this.report().engineVersion;
  });
  protected readonly repoLink = computed(() => repoRouteCommands(this.report().repository.slug));
  protected readonly commitParams = computed(() => commitLookupParams(this.report().commitSha));

  /** `skipped` grouped by reason, in the API's order (`budget` and `too_large` first). */
  protected readonly skipGroups = computed<SkipGroup[]>(() => {
    const groups = new Map<string, SkipGroup>();
    for (const s of this.report().skipped) {
      const label = skipReasonLabel(s.reason);
      const g = groups.get(label) ?? { label, entries: [] };
      g.entries.push(s);
      groups.set(label, g);
    }
    return [...groups.values()];
  });
  protected readonly listedSkipped = computed(() =>
    this.report().skipped.reduce((n, s) => n + s.files, 0),
  );
}

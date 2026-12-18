import { Component, computed, input } from '@angular/core';
import { ReportSummary } from '../core/models';
import { VerdictBadge } from './verdict-badge';

/**
 * What every place that shows a report or report summary must show (api-web.md 8.4): the verdict
 * badge, the "partial review" label next to it, who decided (model or vote, as given by the API,
 * never recomputed), and the summary. The disclaimer under "safe" is
 * shown only in the large (single-report) view, not in feed or history lists.
 * `summary` is untrusted LLM output and is rendered as plain text only (api-web.md 8.3).
 */
@Component({
  selector: 'rv-verdict-summary',
  imports: [VerdictBadge],
  template: `
    @let r = report();
    <div class="verdict-summary" [class.verdict-summary--lg]="size() === 'lg'">
      <div class="verdict-summary__badges">
        <rv-verdict-badge [verdict]="r.verdict" [size]="size()" />
        @if (r.coverage.status === 'partial') {
          <span class="tag tag--warn">Partial review: some source files were not reviewed</span>
        }
      </div>
      @if (r.reviewers.length > 1) {
        <div class="who-decided">
          <span class="who-decided__votes">Majority of {{ completed() }} {{ completed() === 1 ? 'model' : 'models' }}:
            {{ r.votes.safe }} safe, {{ r.votes.scary }} scary, {{ r.votes.unsafe }} unsafe.</span>
          <ul class="who-decided__list" aria-label="Verdict of each model">
            @for (m of r.reviewers; track m.reviewId) {
              <li>{{ m.modelId }}: {{ m.status === 'completed' ? m.verdict : 'failed' }}</li>
            }
          </ul>
        </div>
      } @else {
        <p class="who-decided">Reviewed by {{ r.reviewers[0]?.modelId ?? r.model }}</p>
      }
      <p class="verdict-summary__text">{{ r.summary }}</p>
      @if (r.verdict === 'safe' && size() === 'lg') {
        <p class="disclaimer">An AI reviewer read this commit and found nothing concerning. This is not a guarantee.</p>
      }
    </div>
  `,
})
export class VerdictSummary {
  readonly report = input.required<ReportSummary>();
  readonly size = input<'sm' | 'lg'>('sm');

  protected readonly completed = computed(
    () => this.report().reviewers.filter((m) => m.status === 'completed').length,
  );
}

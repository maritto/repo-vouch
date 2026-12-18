import { Component, computed, input, output } from '@angular/core';
import { RouterLink } from '@angular/router';
import { SubmitTarget } from '../core/check-submission.service';
import { describeRef, shortSha } from '../core/format';
import { CheckRequest, LookupResult, ReportSummary } from '../core/models';
import { ReportDetails } from './report-details';
import { ReportSummaryCard } from './report-summary-card';
import { RequestCheckAction } from './request-check';
import { RequestStatusView } from './request-status';
import { TimeText } from './time';
import { VerdictSummary } from './verdict-summary';

interface RelatedEntry {
  report: ReportSummary;
  labels: string[];
}

/**
 * Presentation of a `LookupResult` following api-web.md 8.1 and the rule of SM 9.4:
 * when `match` is not `confirmed` the requested ref is stated as not confirmed, and verdicts
 * from `related` are only shown inside a separate block, each labelled with its own commit.
 */
@Component({
  selector: 'rv-lookup-result',
  imports: [
    RouterLink,
    TimeText,
    VerdictSummary,
    ReportDetails,
    ReportSummaryCard,
    RequestCheckAction,
    RequestStatusView,
  ],
  template: `
    @let r = result();
    <section class="lookup" [attr.data-match]="r.match" aria-labelledby="lookup-headline">
      @switch (r.match) {
        @case ('confirmed') {
          @if (r.report; as rep) {
            <h2 class="visually-hidden" id="lookup-headline">Result for {{ refText() }}</h2>
            <rv-verdict-summary [report]="rep" size="lg" />
            <p class="observed">
              This verdict applies to commit <code class="sha">{{ rep.commitSha }}</code>.
              @if (namedRef()) {
                <strong>{{ refText() }}</strong> pointed to this commit when last observed at
                <rv-time [value]="r.refObservedAt" />.
              }
            </p>
            <rv-report-details [report]="rep" />
            <p><a class="btn btn--secondary" [routerLink]="['/reports', rep.id]">Open the report page</a></p>
          }
        }
        @case ('ref_unconfirmed') {
          <div class="unconfirmed">
            <span class="state-pill"><span aria-hidden="true">?</span> Not confirmed</span>
            <h2 class="lookup__headline" id="lookup-headline">{{ unconfirmedHeadline() }}</h2>
            <p>
              RepoVouch has no verdict for {{ refText() }} of <strong>{{ r.repository.slug }}</strong>.
              @if (r.ref.type !== 'commit') {
                Verdicts belong to exact commits; branches and tags can move.
              }
            </p>
          </div>
        }
        @default {
          <div class="unconfirmed">
            <span class="state-pill"><span aria-hidden="true">?</span> Not checked</span>
            <h2 class="lookup__headline" id="lookup-headline">This repository has not been checked.</h2>
            <p>
              RepoVouch has no results for <strong>{{ r.repository.slug }}</strong> yet
              @if (r.ref.type !== 'default_branch') { (you asked about {{ refText() }}) }.
            </p>
          </div>
        }
      }

      <div class="lookup__action">
        @if (r.pendingRequest; as pending) {
          <rv-request-status
            [requestId]="pending.id"
            [initial]="pending"
            [compact]="true"
            (terminal)="pendingFinished.emit($event)"
          />
        } @else if (r.canRequestCheck) {
          @if (r.match === 'confirmed') {
            <p>This result is no longer current. A new check will look at the code again.</p>
          }
          <rv-request-check [target]="target()" [label]="actionLabel()" />
        }
      </div>

      @if (r.match === 'ref_unconfirmed' && r.related; as rel) {
        <section class="related" aria-labelledby="related-title">
          <h3 id="related-title">What we know about this repository</h3>
          <p class="related__note">
            The results below are about <strong>other commits</strong>, not about {{ refText() }}.
            They do not tell you whether the ref you asked about is safe.
          </p>
          <ul class="report-list">
            @for (e of relatedEntries(); track e.report.id) {
              <li><rv-report-summary-card [report]="e.report" [heading]="e.labels.join(' · ')" /></li>
            }
          </ul>
          <p class="muted small">
            {{ rel.reportedCommitCount }} commit{{ rel.reportedCommitCount === 1 ? '' : 's' }} of this repository
            {{ rel.reportedCommitCount === 1 ? 'has' : 'have' }} been checked. See the history below.
          </p>
        </section>
      }
    </section>
  `,
})
export class LookupResultView {
  readonly result = input.required<LookupResult>();
  /** Exactly the repository, ref and refType of the lookup on screen (api-web.md 8.2). */
  readonly target = input.required<SubmitTarget>();
  readonly pendingFinished = output<CheckRequest>();

  protected readonly refText = computed(() => describeRef(this.result().ref));
  protected readonly namedRef = computed(() => this.result().ref.type !== 'commit' && !!this.result().refObservedAt);
  protected readonly unconfirmedHeadline = computed(() => {
    const r = this.result();
    switch (r.reason) {
      case 'commit_not_checked':
        return 'This commit has not been checked.';
      case 'ref_not_seen':
        return 'This branch or tag has not been checked.';
      case 'ref_stale': {
        const kind = r.ref.type === 'tag' ? 'tag' : 'branch';
        const when = r.refObservedAt ? new Date(r.refObservedAt).toLocaleString() : 'an unknown time';
        return `This ${kind} was last checked at commit ${r.resolvedCommitSha ?? 'unknown'} on ${when}. It may have changed since.`;
      }
      default:
        return 'This ref cannot be confirmed.';
    }
  });

  protected readonly actionLabel = computed(() => {
    switch (this.result().match) {
      case 'confirmed':
        return 'Re-check';
      case 'ref_unconfirmed':
        return 'Request check of this ref';
      default:
        return 'Request check';
    }
  });

  /** `related` entries, deduplicated by report ID, each labelled with its own role, commit and ref. */
  protected readonly relatedEntries = computed<RelatedEntry[]>(() => {
    const r = this.result();
    const rel = r.related;
    if (!rel) return [];
    const map = new Map<string, RelatedEntry>();
    const add = (report: ReportSummary | null, label: string) => {
      if (!report) return;
      const entry = map.get(report.id) ?? { report, labels: [] };
      entry.labels.push(label);
      map.set(report.id, entry);
    };
    const c = (rep: ReportSummary | null) => (rep ? `commit ${shortSha(rep.commitSha)}` : '');
    add(rel.refLastReport, `Last check of ${this.refText()} (${c(rel.refLastReport)}, before the ref went stale)`);
    const defName = r.repository.defaultBranch;
    add(
      rel.defaultBranchReport,
      `Default branch${defName ? ' ' + defName : ''} as last observed (${c(rel.defaultBranchReport)})`,
    );
    add(rel.latestReport, `Most recent check of this repository (${c(rel.latestReport)})`);
    return [...map.values()];
  });
}

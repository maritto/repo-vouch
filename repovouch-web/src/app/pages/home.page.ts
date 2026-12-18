import { Component, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { InfoService } from '../core/info.service';
import { formatDuration } from '../core/format';
import { ReportList } from '../shared/report-list';
import { SearchForm } from '../shared/search-form';

@Component({
  selector: 'rv-home-page',
  imports: [SearchForm, ReportList, RouterLink],
  template: `
    <section class="hero">
      <h1>Is this repository safe to use?</h1>
      <p class="lead">
        {{ info.instanceName() }} has an AI reviewer read the code of a source repository and tells you,
        for an exact commit, whether it is safe, scary or unsafe, and why. Look up a repository, optionally
        pinned to a branch, tag or commit.
      </p>
      <rv-search-form />
      @if (info.info(); as i) {
        <p class="muted small">
          Verdicts always belong to one commit. Branch and tag results are trusted for
          {{ duration(i.limits.refFreshnessSeconds) }} after the branch or tag was last observed.
          <a routerLink="/about">How it works</a>
        </p>
      }
    </section>

    <section class="section" aria-labelledby="recent-title">
      <h2 id="recent-title">Recent checks</h2>
      <p class="muted small">Every check on this instance is public and listed here, newest first.</p>
      <rv-report-list [pageSize]="10" emptyText="No checks have completed on this instance yet." />
    </section>
  `,
})
export class HomePage {
  protected readonly info = inject(InfoService);
  protected readonly duration = formatDuration;
}

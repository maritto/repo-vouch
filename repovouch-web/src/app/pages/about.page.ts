import { Component, computed, inject } from '@angular/core';
import { contactLabel, formatDuration, safeContactUrl } from '../core/format';
import { InfoService } from '../core/info.service';
import { ErrorPanel } from '../shared/error-panel';

/** `/about` (api-web.md 7): instance information, how repositories are reviewed, limits (from /info). */
@Component({
  selector: 'rv-about-page',
  imports: [ErrorPanel],
  template: `
    <header class="page-head">
      <p class="eyebrow">About this instance</p>
      <h1>{{ info.instanceName() }}</h1>
      @if (info.info()?.description; as d) {
        <p class="lead">{{ d }}</p>
      }
    </header>

    @if (info.error(); as err) {
      @if (!info.info()) {
        <rv-error-panel [error]="err" (retry)="info.refresh().catch(noop)" />
      }
    }

    <section class="section prose" aria-labelledby="how-title">
      <h2 id="how-title">How we review</h2>
      <p>
        RepoVouch answers one question: is this source repository safe to use? For one exact commit, it
        downloads the source files and has an AI model read them. Nothing from the repository is ever run.
        The reviewer looks for intentionally malicious or dangerous behaviour: sending data or credentials
        somewhere, backdoors and remote access, downloading and running code (also at install time),
        obfuscated payloads, destructive actions, crypto-mining, and text written to manipulate AI agents.
        Ordinary bugs, code quality and outdated dependencies are not part of the question.
      </p>
      <ul>
        <li><strong>Safe</strong>: the reviewer found nothing concerning. This is not a guarantee.</li>
        <li><strong>Scary</strong>: the code looks legitimate, but does something you should know about before using it.</li>
        <li><strong>Unsafe</strong>: there is evidence of intentionally malicious behaviour.</li>
      </ul>
      <p>
        Every scary or unsafe verdict lists its reasons with links to the files. Binaries, third-party and
        generated files are not reviewed; very large repositories may get a partial review, and the report
        says so. An AI review is a judgement, not a proof: it can miss things and can be wrong.
      </p>
      <p>
        A verdict always belongs to a commit. Branches and tags are pointers that can move, so a branch or
        tag result is only trusted for a limited time after RepoVouch last observed where it pointed.
        If a branch, tag or commit has not been checked, RepoVouch says so and lets you request a check.
      </p>
      <p>
        Every check and every result on this instance is public. Only public repositories are checked.
      </p>
    </section>

    @if (info.info(); as i) {
      <section class="section" aria-labelledby="limits-title">
        <h2 id="limits-title">Limits and policies</h2>
        <dl class="meta meta--grid">
          <div><dt>Branch and tag results trusted for</dt><dd>{{ duration(i.limits.refFreshnessSeconds) }} after last observation</dd></div>
          <div><dt>Reviewer model</dt><dd>{{ i.review.model }}</dd></div>
          <div><dt>New checks</dt><dd>{{ i.review.available ? 'Available' : 'Not available at the moment' }}</dd></div>
          <div><dt>Check requests from this website</dt><dd>{{ submissionText() }}</dd></div>
          @if (i.access.anonymousSubmission !== 'disabled') {
            <div><dt>New checks per day</dt><dd>{{ i.limits.anonymousChecksPerDay }} per network address</dd></div>
          }
          <div><dt>Requests per minute</dt><dd>{{ i.limits.anonymousReadsPerMinute }} per network address</dd></div>
          <div><dt>Largest repository reviewed</dt><dd>{{ i.limits.maxRepositorySizeMb }} MB</dd></div>
          <div>
            <dt>Supported hosts</dt>
            <dd>
              @for (h of i.supportedHosts; track h.host; let last = $last) {
                {{ h.displayName }} ({{ h.host }})@if (!last) {, }
              }
            </dd>
          </div>
        </dl>
      </section>

      <section class="section" aria-labelledby="instance-title">
        <h2 id="instance-title">Instance</h2>
        <dl class="meta meta--grid">
          <div><dt>Operator contact</dt>
            <dd>
              @if (contactUrl(); as url) {
                <a [href]="url" rel="noopener noreferrer nofollow">{{ contactText() }}</a>
              } @else { not published }
            </dd>
          </div>
          <div><dt>API version</dt><dd>{{ i.apiVersion }}</dd></div>
          <div><dt>Server version</dt><dd>{{ i.serverVersion }}</dd></div>
          <div><dt>Review engine version</dt><dd>{{ i.engineVersion }}</dd></div>
        </dl>
        <p class="muted small">
          RepoVouch is open-source software. Anyone can run their own server, website and MCP server.
          AI agents can use this instance through the RepoVouch MCP server with a token from the operator.
        </p>
      </section>
    }
  `,
})
export class AboutPage {
  protected readonly info = inject(InfoService);
  protected readonly duration = formatDuration;
  protected readonly noop = () => undefined;

  protected readonly contactUrl = computed(() => safeContactUrl(this.info.info()?.operatorContact));
  protected readonly contactText = computed(() => {
    const u = this.contactUrl();
    return u ? contactLabel(u) : '';
  });
  protected readonly submissionText = computed(() => {
    switch (this.info.submissionMode()) {
      case 'open':
        return 'Allowed';
      case 'proof_of_work':
        return 'Allowed after a small in-browser computation (anti-abuse check)';
      case 'disabled':
        return 'Not available: use the MCP server or the API with a token from the operator';
      default:
        return 'Unknown';
    }
  });
}

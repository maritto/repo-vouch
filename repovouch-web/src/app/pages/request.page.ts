import { Component, computed, inject, input } from '@angular/core';
import { Router } from '@angular/router';
import { SubmitCheckResponse } from '../core/models';
import { REQUEST_STATE_KEY } from '../shared/request-check';
import { RequestStatusView } from '../shared/request-status';

/** `/requests/{requestId}` (api-web.md 5.4, 7): shareable status page with polling. */
@Component({
  selector: 'rv-request-page',
  imports: [RequestStatusView],
  template: `
    <header class="page-head">
      <p class="eyebrow">Check request <code>{{ id() }}</code></p>
      <h1>Check status</h1>
      @switch (submitted()?.disposition) {
        @case ('created') {
          <p>Your check request was accepted and queued.</p>
        }
        @case ('joined') {
          <p>A check of this ref was already queued or running, so you joined it. No quota was used.</p>
        }
        @case ('already_current') {
          <p>This ref already has a current result, so no new check was needed.</p>
        }
      }
    </header>
    <rv-request-status [requestId]="id()" [initial]="initial()" />
  `,
})
export class RequestPage {
  private readonly router = inject(Router);
  readonly id = input.required<string>();

  /** The submission response handed over by the "Request check" action, if any. */
  protected readonly submitted = computed<SubmitCheckResponse | null>(() => {
    const state = this.navState;
    return state && state.request?.id === this.id() ? state : null;
  });
  protected readonly initial = computed(() => this.submitted()?.request ?? null);

  private readonly navState = (this.router.currentNavigation()?.extras.state?.[REQUEST_STATE_KEY] ??
    null) as SubmitCheckResponse | null;
}

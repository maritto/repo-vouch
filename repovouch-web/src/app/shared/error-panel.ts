import { Component, computed, inject, input, output } from '@angular/core';
import { describeError } from '../core/error-text';
import { InfoService } from '../core/info.service';

/** Renders an API error (api-web.md 8.5) with an optional retry button and the trace ID. */
@Component({
  selector: 'rv-error-panel',
  template: `
    @let t = text();
    <div class="callout callout--error" role="alert">
      <p class="callout__title">{{ t.title }}</p>
      @if (t.message) {
        <p>{{ t.message }}</p>
      }
      @for (d of t.details; track $index) {
        <p class="muted">{{ d }}</p>
      }
      @if (t.traceId) {
        <p class="muted small">Trace ID: <code>{{ t.traceId }}</code></p>
      }
      @if (t.retryable && showRetry()) {
        <button type="button" class="btn btn--secondary" (click)="retry.emit()">Try again</button>
      }
    </div>
  `,
})
export class ErrorPanel {
  private readonly info = inject(InfoService);
  readonly error = input.required<unknown>();
  readonly showRetry = input(true);
  readonly retry = output<void>();

  protected readonly text = computed(() => describeError(this.error(), this.info.info()));
}

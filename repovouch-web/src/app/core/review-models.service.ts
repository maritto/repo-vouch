import { Injectable, inject, signal } from '@angular/core';
import { ApiService } from './api.service';
import { ModelInfo } from './models';

/**
 * `GET /api/v1/models` for the model selector (api-web.md 5.8): loaded once, when the
 * "Request check" action is first shown, and cached for the session. `reload()` re-fetches it
 * after `400 unknown_model`. A failed load leaves the list empty, so no selector is offered and
 * submissions go without `models` (the default model).
 */
@Injectable({ providedIn: 'root' })
export class ReviewModelsService {
  private readonly api = inject(ApiService);
  private readonly _models = signal<ModelInfo[]>([]);
  private pending: Promise<void> | null = null;

  /** The configured models in the operator's order; empty until loaded or after a failure. */
  readonly models = this._models.asReadonly();

  ensure(): Promise<void> {
    if (!this.pending) {
      this.pending = this.api
        .getModels()
        .then((list) => this._models.set(list.models ?? []))
        .catch(() => {
          this._models.set([]);
        });
    }
    return this.pending;
  }

  reload(): Promise<void> {
    this.pending = null;
    return this.ensure();
  }
}

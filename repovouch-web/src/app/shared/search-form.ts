import { Component, computed, inject, input, linkedSignal, signal } from '@angular/core';
import { Router } from '@angular/router';
import { ApiError } from '../core/api-error';
import { ApiService } from '../core/api.service';
import { describeError } from '../core/error-text';
import { repoRouteCommands } from '../core/format';
import { InfoService } from '../core/info.service';
import { INPUT_REF_TYPES, InputRefType, LookupResult } from '../core/models';
import { ErrorPanel } from './error-panel';

/** Router navigation state used to hand a fresh lookup to the repository page (saves a request). */
export const LOOKUP_STATE_KEY = 'rvLookup';

export interface LookupState {
  repository: string;
  ref: string | null;
  refType: InputRefType | null;
  result: LookupResult;
}

type Field = 'repository' | 'ref' | 'refType';

/**
 * Search box: repository (URL or `owner/repo`) plus an optional branch, tag or commit.
 * The input is sent to the API as typed (trimmed); the API alone parses it (SM 2.3, 3.3).
 * On success the page navigates to the canonical `/repo/{slug}` route.
 */
@Component({
  selector: 'rv-search-form',
  imports: [ErrorPanel],
  template: `
    <form class="search" (submit)="onSubmit($event)" novalidate role="search" aria-label="Check a repository">
      <div class="search__row">
        <div class="field field--grow">
          <label for="rv-repo">Repository</label>
          <input
            id="rv-repo"
            name="repository"
            type="text"
            autocomplete="off"
            autocapitalize="off"
            spellcheck="false"
            [placeholder]="placeholder()"
            [value]="repository()"
            (input)="repository.set(inputValue($event))"
            [attr.aria-invalid]="!!fieldErrors()['repository']"
            aria-describedby="rv-repo-hint rv-repo-err"
            required
          />
          <p class="hint" id="rv-repo-hint">{{ hint() }}</p>
          <p class="field-error" id="rv-repo-err" aria-live="polite">{{ fieldErrors()['repository'] }}</p>
        </div>
        <div class="field">
          <label for="rv-ref">Branch, tag or commit <span class="muted">(optional)</span></label>
          <input
            id="rv-ref"
            name="ref"
            type="text"
            autocomplete="off"
            autocapitalize="off"
            spellcheck="false"
            placeholder="default branch"
            [value]="ref()"
            (input)="ref.set(inputValue($event))"
            [attr.aria-invalid]="!!fieldErrors()['ref']"
            aria-describedby="rv-ref-err"
          />
          <p class="field-error" id="rv-ref-err" aria-live="polite">{{ fieldErrors()['ref'] }}</p>
        </div>
        <div class="field">
          <label for="rv-reftype">Ref type</label>
          <select
            id="rv-reftype"
            name="refType"
            [value]="refType()"
            (change)="refType.set(inputValue($event))"
            [disabled]="!ref().trim()"
            [attr.aria-invalid]="!!fieldErrors()['refType']"
            aria-describedby="rv-reftype-err"
          >
            <option value="">Auto-detect</option>
            @for (t of refTypes; track t) {
              <option [value]="t">{{ t }}</option>
            }
          </select>
          <p class="field-error" id="rv-reftype-err" aria-live="polite">{{ fieldErrors()['refType'] }}</p>
        </div>
        <div class="field field--action">
          <button class="btn btn--primary" type="submit" [disabled]="busy()">
            {{ busy() ? 'Checking…' : 'Look up' }}
          </button>
        </div>
      </div>
      @if (formError(); as fe) {
        <p class="field-error" role="alert">{{ fe }}</p>
      }
      @if (otherError(); as err) {
        <rv-error-panel [error]="err" (retry)="submitNow()" />
      }
    </form>
  `,
})
export class SearchForm {
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  private readonly info = inject(InfoService);

  readonly initialRepository = input('');
  readonly initialRef = input('');
  readonly initialRefType = input('');

  protected readonly repository = linkedSignal(() => this.initialRepository());
  protected readonly ref = linkedSignal(() => this.initialRef());
  protected readonly refType = linkedSignal(() => this.initialRefType());

  protected readonly busy = signal(false);
  protected readonly fieldErrors = signal<Partial<Record<Field, string>>>({});
  protected readonly formError = signal<string | null>(null);
  protected readonly otherError = signal<unknown>(null);
  protected readonly refTypes = INPUT_REF_TYPES;

  protected readonly placeholder = computed(() => {
    const host = this.info.info()?.defaultHost ?? 'github.com';
    return `owner/name or https://${host}/owner/name`;
  });

  protected readonly hint = computed(() => {
    const i = this.info.info();
    if (!i) return 'Paste a repository URL or type owner/name.';
    const hosts = i.supportedHosts.map((h) => h.displayName).join(', ');
    return `Supported: ${hosts}. A plain owner/name uses ${i.defaultHost}.`;
  });

  protected inputValue(ev: Event): string {
    return (ev.target as HTMLInputElement | HTMLSelectElement).value;
  }

  protected onSubmit(ev: Event): void {
    ev.preventDefault();
    void this.submitNow();
  }

  async submitNow(): Promise<void> {
    if (this.busy()) return;
    const repository = this.repository().trim();
    const ref = this.ref().trim() || null;
    const refType = ref && isInputRefType(this.refType()) ? (this.refType() as InputRefType) : null;
    this.fieldErrors.set({});
    this.formError.set(null);
    this.otherError.set(null);
    if (!repository) {
      this.fieldErrors.set({ repository: 'Enter a repository, for example owner/name.' });
      return;
    }
    this.busy.set(true);
    try {
      const result = await this.api.lookup({ repository, ref, refType });
      const state: LookupState = { repository: result.repository.slug, ref, refType, result };
      const queryParams: Record<string, string> = {};
      if (ref) queryParams['ref'] = ref;
      if (ref && refType) queryParams['refType'] = refType;
      await this.router.navigate(repoRouteCommands(result.repository.slug), {
        queryParams,
        state: { [LOOKUP_STATE_KEY]: state },
      });
    } catch (e) {
      this.showError(e);
    } finally {
      this.busy.set(false);
    }
  }

  private showError(e: unknown): void {
    const err = ApiError.fromHttpError(e);
    const text = describeError(err, this.info.info());
    switch (err.code) {
      case 'invalid_repository':
        this.fieldErrors.set({ repository: text.message });
        return;
      case 'unsupported_host':
        this.fieldErrors.set({ repository: [text.message, ...text.details].join(' ') });
        return;
      case 'invalid_ref':
        this.fieldErrors.set({ ref: text.message });
        return;
      case 'invalid_request': {
        const errors = err.problem?.errors ?? {};
        const mapped: Partial<Record<Field, string>> = {};
        const rest: string[] = [];
        for (const [key, msgs] of Object.entries(errors)) {
          const field = (['repository', 'ref', 'refType'] as Field[]).find(
            (f) => f.toLowerCase() === key.toLowerCase(),
          );
          if (field) mapped[field] = msgs.join(' ');
          else rest.push(...msgs.map((m) => `${key}: ${m}`));
        }
        this.fieldErrors.set(mapped);
        if (rest.length || !Object.keys(mapped).length) {
          this.formError.set([text.message, ...rest].filter(Boolean).join(' '));
        }
        return;
      }
      default:
        this.otherError.set(err);
    }
  }
}

function isInputRefType(v: string): v is InputRefType {
  return (INPUT_REF_TYPES as readonly string[]).includes(v);
}

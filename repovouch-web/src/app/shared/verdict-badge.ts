import { Component, computed, input } from '@angular/core';
import { VERDICT_META } from '../core/format';
import { Verdict } from '../core/models';

/**
 * Verdict badge (api-web.md 8.4): green "Safe", amber "Scary", red "Unsafe". Each has its own
 * glyph and shape and always shows its text label, so it never relies on colour alone.
 * Also used for a reason's level (`scary` / `unsafe`), with `prefix="Level"`.
 */
@Component({
  selector: 'rv-verdict-badge',
  template: `
    <span
      [class]="'verdict verdict--' + verdict()"
      [class.verdict--lg]="size() === 'lg'"
      [attr.title]="meta().summary"
    >
      <span class="verdict__icon" aria-hidden="true">{{ meta().icon }}</span>
      <span class="verdict__label"><span class="visually-hidden">{{ prefix() }}: </span>{{ meta().label }}</span>
    </span>
  `,
})
export class VerdictBadge {
  readonly verdict = input.required<Verdict>();
  readonly size = input<'sm' | 'lg'>('sm');
  /** Screen-reader prefix. */
  readonly prefix = input('Verdict');

  protected readonly meta = computed(() => VERDICT_META[this.verdict()]);
}

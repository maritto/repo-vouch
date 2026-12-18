import { Component, computed, input } from '@angular/core';
import { absoluteTime, relativeTime } from '../core/format';

/** `<time>` with a local absolute time, a relative hint and the exact UTC value as tooltip. */
@Component({
  selector: 'rv-time',
  template: `@if (value(); as v) {
    <time [attr.datetime]="v" [attr.title]="v">{{ text() }}</time>
  } @else {
    <span>unknown</span>
  }`,
})
export class TimeText {
  readonly value = input<string | null | undefined>(null);
  /** `both` (default): "Dec 12, 2026, 9:14 AM (6 hours ago)". */
  readonly mode = input<'both' | 'absolute' | 'relative'>('both');

  protected readonly text = computed(() => {
    const v = this.value();
    if (!v) return '';
    switch (this.mode()) {
      case 'absolute':
        return absoluteTime(v);
      case 'relative':
        return relativeTime(v);
      default:
        return `${absoluteTime(v)} (${relativeTime(v)})`;
    }
  });
}

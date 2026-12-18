import { Component, input } from '@angular/core';
import { categoryLabel, locationText, safeHttpUrl } from '../core/format';
import { Reason } from '../core/models';
import { VerdictBadge } from './verdict-badge';

/**
 * A list of reasons (api-web.md 8.4): level badge, category label, title, explanation and
 * locations. Title, explanation and paths are untrusted and rendered as plain text; only http(s)
 * `url` values become links (api-web.md 8.3). `nested` lowers the title heading level for use
 * inside a model review block.
 */
@Component({
  selector: 'rv-reason-list',
  imports: [VerdictBadge],
  template: `
    <ol class="reasons">
      @for (reason of reasons(); track $index) {
        <li class="reason">
          <p class="reason__head">
            <rv-verdict-badge [verdict]="reason.level" prefix="Level" />
            <span class="tag">{{ category(reason.category) }}</span>
          </p>
          @if (nested()) {
            <h4 class="reason__title">{{ reason.title }}</h4>
          } @else {
            <h3 class="reason__title">{{ reason.title }}</h3>
          }
          <p class="reason__text">{{ reason.explanation }}</p>
          <ul class="reason__locations" aria-label="Where">
            @for (loc of reason.locations; track $index) {
              <li>
                @if (link(loc.url); as url) {
                  <a [href]="url" target="_blank" rel="noopener noreferrer nofollow"><code>{{ location(loc) }}</code></a>
                } @else {
                  <code>{{ location(loc) }}</code>
                }
              </li>
            }
          </ul>
        </li>
      }
    </ol>
  `,
})
export class ReasonList {
  readonly reasons = input.required<Reason[]>();
  readonly nested = input(false);

  protected readonly category = categoryLabel;
  protected readonly location = locationText;
  protected readonly link = safeHttpUrl;
}

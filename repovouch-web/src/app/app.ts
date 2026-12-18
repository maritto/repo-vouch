import { Component, computed, inject } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { contactLabel, safeContactUrl } from './core/format';
import { InfoService } from './core/info.service';
import { NoticeService } from './core/notice.service';
import { ThemeService } from './core/theme.service';

@Component({
  selector: 'rv-root',
  imports: [RouterOutlet, RouterLink, RouterLinkActive],
  template: `
    <a class="skip-link" href="#main" (click)="skip($event)">Skip to content</a>
    <header class="site-header">
      <div class="container site-header__inner">
        <a routerLink="/" class="brand">
          <span class="brand__mark" aria-hidden="true">RV</span>
          <span class="brand__name">{{ info.instanceName() }}</span>
        </a>
        <nav aria-label="Main">
          <ul class="nav">
            <li><a routerLink="/" routerLinkActive="is-active" [routerLinkActiveOptions]="{ exact: true }" ariaCurrentWhenActive="page">Search</a></li>
            <li><a routerLink="/about" routerLinkActive="is-active" ariaCurrentWhenActive="page">About</a></li>
            <li>
              <button type="button" class="btn btn--ghost theme-toggle" (click)="theme.cycle()" [attr.aria-label]="themeLabel()" [attr.title]="themeLabel()">
                <span aria-hidden="true">{{ themeIcon() }}</span>
                <span class="theme-toggle__text">{{ themeText() }}</span>
              </button>
            </li>
          </ul>
        </nav>
      </div>
    </header>

    <div class="notices" aria-live="polite" aria-atomic="false">
      @for (n of notices.notices(); track n.id) {
        <div [class]="'notice notice--' + n.tone">
          <span>{{ n.message }}</span>
          <button type="button" class="btn btn--ghost" (click)="notices.dismiss(n.id)" aria-label="Dismiss">✕</button>
        </div>
      }
    </div>

    @if (info.error()?.code === 'unauthorized') {
      <div class="container">
        <p class="callout callout--error" role="alert">
          This instance requires an API token and has no public website access.
        </p>
      </div>
    }

    <main id="main" class="container main" tabindex="-1">
      <router-outlet />
    </main>

    <footer class="site-footer">
      <div class="container site-footer__inner">
        <p>
          {{ info.instanceName() }} · AI code review, not a guarantee. All checks are public.
          @if (contactUrl(); as url) {
            · Operator: <a [href]="url" rel="noopener noreferrer nofollow">{{ contactText() }}</a>
          }
        </p>
        <p class="muted small">
          Powered by RepoVouch, open-source and self-hostable.
          @if (info.info(); as i) { Engine {{ i.engineVersion }}. }
        </p>
      </div>
    </footer>
  `,
})
export class App {
  protected readonly info = inject(InfoService);
  protected readonly notices = inject(NoticeService);
  protected readonly theme = inject(ThemeService);

  protected readonly contactUrl = computed(() => safeContactUrl(this.info.info()?.operatorContact));
  protected readonly contactText = computed(() => {
    const u = this.contactUrl();
    return u ? contactLabel(u) : '';
  });

  protected readonly themeText = computed(() => {
    switch (this.theme.preference()) {
      case 'light':
        return 'Light';
      case 'dark':
        return 'Dark';
      default:
        return 'Auto';
    }
  });
  protected readonly themeIcon = computed(() => {
    switch (this.theme.preference()) {
      case 'light':
        return '☀';
      case 'dark':
        return '☾';
      default:
        return '◐';
    }
  });
  protected readonly themeLabel = computed(() => `Colour theme: ${this.themeText()}. Activate to change.`);

  protected skip(ev: Event): void {
    ev.preventDefault();
    document.getElementById('main')?.focus();
  }
}

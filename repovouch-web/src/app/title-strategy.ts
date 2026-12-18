import { Injectable, effect, inject, signal } from '@angular/core';
import { Title } from '@angular/platform-browser';
import { RouterStateSnapshot, TitleStrategy } from '@angular/router';
import { InfoService } from './core/info.service';

/** Page titles as "{route title} · {instance name}". */
@Injectable({ providedIn: 'root' })
export class InstanceTitleStrategy extends TitleStrategy {
  private readonly title = inject(Title);
  private readonly info = inject(InfoService);
  private readonly routeTitle = signal<string | undefined>(undefined);

  constructor() {
    super();
    effect(() => {
      const t = this.routeTitle();
      const name = this.info.instanceName();
      this.title.setTitle(t ? `${t} · ${name}` : name);
    });
  }

  override updateTitle(snapshot: RouterStateSnapshot): void {
    this.routeTitle.set(this.buildTitle(snapshot));
  }
}

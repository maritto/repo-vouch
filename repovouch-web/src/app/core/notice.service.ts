import { Injectable, signal } from '@angular/core';

export interface Notice {
  id: number;
  message: string;
  tone: 'info' | 'warning';
}

/**
 * Non-blocking notices (for example "Too many requests, retrying in N seconds",
 * api-web.md 8.5). Rendered by the shell in a polite live region.
 */
@Injectable({ providedIn: 'root' })
export class NoticeService {
  private nextId = 1;
  private readonly _notices = signal<Notice[]>([]);
  readonly notices = this._notices.asReadonly();

  show(message: string, tone: Notice['tone'] = 'info', ttlMs = 8000): number {
    const id = this.nextId++;
    this._notices.update((list) => [...list, { id, message, tone }]);
    if (ttlMs > 0) {
      setTimeout(() => this.dismiss(id), ttlMs);
    }
    return id;
  }

  dismiss(id: number): void {
    this._notices.update((list) => list.filter((n) => n.id !== id));
  }
}

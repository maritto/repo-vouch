import { HttpClient } from '@angular/common/http';
import { Injectable, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { WebConfig } from './models';

export const DEFAULT_CONFIG: WebConfig = { apiBaseUrl: '/api/v1' };

/** Relative URL so the file is always read from the website's own origin (api-web.md 9). */
export const CONFIG_URL = 'config.json';

/**
 * Loads the deploy-time runtime configuration (`config.json`, api-web.md 9) once at startup.
 * One build works for every fork and deployment; only this file differs.
 */
@Injectable({ providedIn: 'root' })
export class ConfigService {
  private readonly http = inject(HttpClient);
  private readonly _config = signal<WebConfig>(DEFAULT_CONFIG);

  readonly config = this._config.asReadonly();

  get apiBaseUrl(): string {
    return this._config().apiBaseUrl;
  }

  async load(): Promise<void> {
    try {
      const raw = await firstValueFrom(
        this.http.get<unknown>(CONFIG_URL, { cache: 'no-cache', credentials: 'omit' }),
      );
      this._config.set(normalizeConfig(raw));
    } catch (err) {
      // A missing or broken config.json must not take the site down: fall back to the
      // documented default (same-origin `/api/v1`).
      console.warn('RepoVouch: could not load config.json, using defaults.', err);
      this._config.set(DEFAULT_CONFIG);
    }
  }
}

export function normalizeConfig(raw: unknown): WebConfig {
  if (!raw || typeof raw !== 'object') {
    return DEFAULT_CONFIG;
  }
  const value = (raw as Record<string, unknown>)['apiBaseUrl'];
  if (typeof value !== 'string' || value.trim() === '') {
    return DEFAULT_CONFIG;
  }
  // The contract says "without trailing slash"; tolerate one anyway.
  return { apiBaseUrl: value.trim().replace(/\/+$/, '') };
}

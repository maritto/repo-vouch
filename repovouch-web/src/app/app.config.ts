import { provideHttpClient, withNoXsrfProtection } from '@angular/common/http';
import {
  ApplicationConfig,
  inject,
  provideAppInitializer,
  provideBrowserGlobalErrorListeners,
} from '@angular/core';
import {
  TitleStrategy,
  provideRouter,
  withComponentInputBinding,
  withInMemoryScrolling,
} from '@angular/router';
import { routes } from './app.routes';
import { ConfigService } from './core/config.service';
import { InfoService } from './core/info.service';
import { InstanceTitleStrategy } from './title-strategy';

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideRouter(
      routes,
      withComponentInputBinding(),
      withInMemoryScrolling({ scrollPositionRestoration: 'enabled', anchorScrolling: 'enabled' }),
    ),
    // Fetch backend (Angular default). No XSRF header: the API uses no cookies and the website
    // sends no custom headers (api-web.md 6.3).
    provideHttpClient(withNoXsrfProtection()),
    { provide: TitleStrategy, useClass: InstanceTitleStrategy },
    provideAppInitializer(async () => {
      // config.json first (it holds the API base URL), then start /info without blocking.
      const config = inject(ConfigService);
      const info = inject(InfoService);
      await config.load();
      info.preload();
    }),
  ],
};

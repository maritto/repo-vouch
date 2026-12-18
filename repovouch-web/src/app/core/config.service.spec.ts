import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { ConfigService, normalizeConfig } from './config.service';

describe('ConfigService', () => {
  let service: ConfigService;
  let http: HttpTestingController;

  beforeEach(() => {
    vi.spyOn(console, 'warn').mockImplementation(() => undefined);
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    service = TestBed.inject(ConfigService);
    http = TestBed.inject(HttpTestingController);
  });

  it('loads config.json from the own origin without caching', async () => {
    const p = service.load();
    const req = http.expectOne('config.json');
    expect(req.request.cache).toBe('no-cache');
    req.flush({ apiBaseUrl: 'https://api.example.org/api/v1/' });
    await p;
    expect(service.apiBaseUrl).toBe('https://api.example.org/api/v1');
  });

  it('falls back to /api/v1 when config.json is missing', async () => {
    const p = service.load();
    http.expectOne('config.json').flush('not found', { status: 404, statusText: 'Not Found' });
    await p;
    expect(service.apiBaseUrl).toBe('/api/v1');
  });

  it('ignores invalid values', () => {
    expect(normalizeConfig({ apiBaseUrl: 42 })).toEqual({ apiBaseUrl: '/api/v1' });
    expect(normalizeConfig(null)).toEqual({ apiBaseUrl: '/api/v1' });
    expect(normalizeConfig({ apiBaseUrl: ' /custom/api/v1 ' })).toEqual({ apiBaseUrl: '/custom/api/v1' });
  });
});

import { Provider } from '@angular/core';
import { ApiService } from '../app/core/api.service';
import { ModelList, ServerInfo } from '../app/core/models';
import { modelList, serverInfo } from './fixtures';

export type FakeApi = { [K in keyof ApiService]: ReturnType<typeof vi.fn> };

/**
 * An ApiService double whose methods are `vi.fn()`s; `getInfo` resolves to the given info and
 * `getModels` to the given list (by default only the default model, so no model selector).
 */
export function createFakeApi(
  info: ServerInfo = serverInfo(),
  models: ModelList = modelList([modelList().models[0]]),
): FakeApi {
  return {
    getInfo: vi.fn(async () => info),
    lookup: vi.fn(),
    submitCheck: vi.fn(),
    getCheckRequest: vi.fn(() => new Promise(() => undefined)),
    getReport: vi.fn(),
    listReports: vi.fn(async () => ({ items: [], nextCursor: null })),
    createChallenge: vi.fn(),
    getModels: vi.fn(async () => models),
  } as unknown as FakeApi;
}

export function provideFakeApi(api: FakeApi): Provider {
  return { provide: ApiService, useValue: api };
}

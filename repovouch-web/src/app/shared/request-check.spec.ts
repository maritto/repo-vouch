import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { ApiError } from '../core/api-error';
import { checkRequest, modelList, problem, serverInfo } from '../../testing/fixtures';
import { ModelList } from '../core/models';
import { FakeApi, createFakeApi, provideFakeApi } from '../../testing/fake-api';
import { POW_WORKER_FACTORY } from '../core/pow/pow.service';
import { InfoService } from '../core/info.service';
import { REQUEST_STATE_KEY, RequestCheckAction } from './request-check';

describe('RequestCheckAction (api-web.md 5.3, 8.2)', () => {
  let api: FakeApi;

  async function setup(
    mode: 'open' | 'proof_of_work' | 'disabled' = 'open',
    reviewAvailable = true,
    models?: ModelList | Error,
  ) {
    api = createFakeApi(
      serverInfo({
        access: { anonymousRead: true, anonymousSubmission: mode },
        review: { available: reviewAvailable, model: 'claude-opus-5-5' },
      }),
    );
    if (models instanceof Error) {
      api.getModels.mockRejectedValue(models);
    } else if (models) {
      api.getModels.mockResolvedValue(models);
    }
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideFakeApi(api),
        { provide: POW_WORKER_FACTORY, useValue: () => null },
      ],
    });
    await TestBed.inject(InfoService).ensure();
    const fixture = TestBed.createComponent(RequestCheckAction);
    fixture.componentRef.setInput('target', { repository: 'github.com/acme-labs/fast-json', ref: 'main', refType: null });
    fixture.componentRef.setInput('label', 'Request check of this ref');
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r));
    await fixture.whenStable();
    return { fixture, el: fixture.nativeElement as HTMLElement };
  }

  it('submits the lookup target and opens the status page with the response', async () => {
    const { el, fixture } = await setup('open');
    const nav = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const res = { disposition: 'created', request: checkRequest() };
    api.submitCheck.mockResolvedValue(res);
    (el.querySelector('button') as HTMLButtonElement).click();
    await fixture.whenStable();
    expect(api.submitCheck).toHaveBeenCalledWith({
      repository: 'github.com/acme-labs/fast-json',
      ref: 'main',
      refType: null,
      proof: null,
    });
    expect(nav).toHaveBeenCalledWith(['/requests', 'req_01JF2ZA6H3V8D5KQ9X2TBWN7CM'], {
      state: { [REQUEST_STATE_KEY]: res },
    });
  });

  it('solves the proof of work (main-thread fallback here) before submitting', async () => {
    const { el, fixture } = await setup('proof_of_work');
    vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    api.createChallenge.mockResolvedValue({
      challenge: 'test-challenge',
      algorithm: 'sha256-leading-zero-bits',
      difficulty: 8,
      expiresAt: '2026-12-13T10:05:00Z',
    });
    api.submitCheck.mockResolvedValue({ disposition: 'created', request: checkRequest() });
    (el.querySelector('button') as HTMLButtonElement).click();
    await vi.waitFor(() => expect(api.submitCheck).toHaveBeenCalled());
    await fixture.whenStable();
    expect(api.submitCheck.mock.calls[0][0].proof).toEqual({ challenge: 'test-challenge', nonce: '44' });
  });

  it('shows the daily quota message and does not navigate', async () => {
    const { el, fixture } = await setup('open');
    const nav = vi.spyOn(TestBed.inject(Router), 'navigate');
    api.submitCheck.mockRejectedValue(
      ApiError.fromHttpError(
        new HttpErrorResponse({
          status: 429,
          error: problem('rate_limited', 429, { bucket: 'checks', resetAt: '2026-12-14T00:00:00Z', retryAfterSeconds: 50000 }),
        }),
      ),
    );
    (el.querySelector('button') as HTMLButtonElement).click();
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r));
    expect(el.querySelector('[role="alert"]')?.textContent).toContain('The request limit for today is reached');
    expect(nav).not.toHaveBeenCalled();
  });

  it('switches to the "disabled" explanation when the server says so', async () => {
    const { el, fixture } = await setup('open');
    api.submitCheck.mockRejectedValue(
      ApiError.fromHttpError(
        new HttpErrorResponse({ status: 403, error: problem('anonymous_submission_disabled', 403) }),
      ),
    );
    (el.querySelector('button') as HTMLButtonElement).click();
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r));
    expect(el.querySelector('button')).toBeNull();
    expect(el.textContent).toContain('with a token issued by the operator');
  });

  it('shows "cannot run new checks" instead of the button when review.available is false', async () => {
    const { el } = await setup('open', false);
    expect(el.querySelector('button')).toBeNull();
    expect(el.textContent).toContain('This instance cannot run new checks at the moment.');
  });

  it('on 503 checks_unavailable: refreshes /info, shows the message and does not retry', async () => {
    const { el, fixture } = await setup('open');
    api.submitCheck.mockRejectedValue(
      ApiError.fromHttpError(new HttpErrorResponse({ status: 503, error: problem('checks_unavailable', 503) })),
    );
    (el.querySelector('button') as HTMLButtonElement).click();
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r));
    expect(api.submitCheck).toHaveBeenCalledTimes(1);
    expect(api.getInfo).toHaveBeenCalledTimes(2);
    expect(el.querySelector('button')).toBeNull();
    expect(el.textContent).toContain('This instance cannot run new checks at the moment.');
  });

  describe('model selector (api-web.md 5.8, 8.2)', () => {
    const submitButton = (el: HTMLElement) =>
      Array.from(el.querySelectorAll('button')).find((b) => b.textContent?.includes('Request check')) as HTMLButtonElement;
    const boxes = (el: HTMLElement) => Array.from(el.querySelectorAll<HTMLInputElement>('.model-select input[type=checkbox]'));
    const threeModels = () =>
      modelList([
        { id: 'claude-opus-5-5', provider: 'anthropic', model: 'claude-opus-5-5', isDefault: false },
        { id: 'gpt-5', provider: 'openai_compatible', model: 'gpt-5', isDefault: true },
        { id: 'local', provider: 'openai_compatible', model: 'llama-4-70b', isDefault: false },
      ]);

    it('shows no selector when only one model is configured, and loads the list once', async () => {
      const { el } = await setup('open');
      expect(api.getModels).toHaveBeenCalledTimes(1);
      expect(el.querySelector('.model-select')).toBeNull();
    });

    it('lists every model with only the default checked, and explains the vote and the quota', async () => {
      const { el } = await setup('open', true, threeModels());
      const labels = Array.from(el.querySelectorAll('.model-select__option')).map((l) => l.textContent?.trim());
      expect(labels).toEqual(['claude-opus-5-5', 'gpt-5', 'local (llama-4-70b)']);
      expect(boxes(el).map((b) => b.checked)).toEqual([false, true, false]);
      expect(el.querySelector('.model-select')?.textContent).toContain(
        'Each selected model reviews the code independently; the verdict is their majority vote.',
      );
      expect(el.querySelector('.model-select')?.textContent).toContain(
        'Each model counts as one check against the daily limit.',
      );
    });

    it('does not let the last checked model be unchecked', async () => {
      const { el, fixture } = await setup('open', true, threeModels());
      expect(boxes(el)[1].disabled).toBe(true);
      boxes(el)[0].click();
      await fixture.whenStable();
      expect(boxes(el).every((b) => !b.disabled)).toBe(true);
      boxes(el)[1].click();
      await fixture.whenStable();
      expect(boxes(el).map((b) => b.checked)).toEqual([true, false, false]);
      expect(boxes(el)[0].disabled).toBe(true);
    });

    it('omits `models` when only the default model is selected', async () => {
      const { el, fixture } = await setup('open', true, threeModels());
      vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
      api.submitCheck.mockResolvedValue({ disposition: 'created', request: checkRequest() });
      submitButton(el).click();
      await fixture.whenStable();
      expect('models' in api.submitCheck.mock.calls[0][0]).toBe(false);
    });

    it('sends the selection in list order', async () => {
      const { el, fixture } = await setup('open', true, threeModels());
      vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
      api.submitCheck.mockResolvedValue({ disposition: 'created', request: checkRequest() });
      boxes(el)[2].click();
      await fixture.whenStable();
      boxes(el)[0].click();
      await fixture.whenStable();
      submitButton(el).click();
      await fixture.whenStable();
      expect(api.submitCheck.mock.calls[0][0].models).toEqual(['claude-opus-5-5', 'gpt-5', 'local']);
    });

    it('sends a single non-default model', async () => {
      const { el, fixture } = await setup('open', true, threeModels());
      vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
      api.submitCheck.mockResolvedValue({ disposition: 'created', request: checkRequest() });
      boxes(el)[2].click();
      await fixture.whenStable();
      boxes(el)[1].click();
      await fixture.whenStable();
      submitButton(el).click();
      await fixture.whenStable();
      expect(api.submitCheck.mock.calls[0][0].models).toEqual(['local']);
    });

    it('offers no selector and submits without models when the model list cannot be loaded', async () => {
      const { el, fixture } = await setup('open', true, new Error('network'));
      vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
      api.submitCheck.mockResolvedValue({ disposition: 'created', request: checkRequest() });
      expect(el.querySelector('.model-select')).toBeNull();
      submitButton(el).click();
      await fixture.whenStable();
      expect(api.submitCheck).toHaveBeenCalledTimes(1);
      expect('models' in api.submitCheck.mock.calls[0][0]).toBe(false);
    });

    it('on 400 unknown_model: reloads the list, shows the detail, resets the selection and does not retry', async () => {
      const { el, fixture } = await setup('open', true, threeModels());
      const nav = vi.spyOn(TestBed.inject(Router), 'navigate');
      api.submitCheck.mockRejectedValue(
        ApiError.fromHttpError(
          new HttpErrorResponse({
            status: 400,
            error: problem('unknown_model', 400, { detail: 'Unknown model local.' }),
          }),
        ),
      );
      api.getModels.mockResolvedValue(modelList());
      boxes(el)[2].click();
      await fixture.whenStable();
      submitButton(el).click();
      await fixture.whenStable();
      await new Promise((r) => setTimeout(r));
      await fixture.whenStable();
      expect(api.submitCheck).toHaveBeenCalledTimes(1);
      expect(api.getModels).toHaveBeenCalledTimes(2);
      expect(nav).not.toHaveBeenCalled();
      expect(el.querySelector('[role="alert"]')?.textContent).toContain('Unknown model local.');
      const labels = Array.from(el.querySelectorAll('.model-select__option')).map((l) => l.textContent?.trim());
      expect(labels).toEqual(['claude-opus-5-5', 'gpt-5']);
      expect(boxes(el).map((b) => b.checked)).toEqual([true, false]);
    });

    it('adds that each model counts as one check to the daily quota message', async () => {
      const { el, fixture } = await setup('open', true, threeModels());
      api.submitCheck.mockRejectedValue(
        ApiError.fromHttpError(
          new HttpErrorResponse({
            status: 429,
            error: problem('rate_limited', 429, { bucket: 'checks', resetAt: '2026-12-14T00:00:00Z' }),
          }),
        ),
      );
      boxes(el)[0].click();
      await fixture.whenStable();
      submitButton(el).click();
      await fixture.whenStable();
      await new Promise((r) => setTimeout(r));
      await fixture.whenStable();
      expect(el.textContent).toContain('The request limit for today is reached');
      expect(el.textContent).toContain('Each selected model counts as one check.');
    });
  });
});

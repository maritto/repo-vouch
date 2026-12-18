import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { checkRequest, problem, serverInfo } from '../../testing/fixtures';
import { ApiError } from './api-error';
import { ApiService } from './api.service';
import { CheckSubmissionService, SubmissionDisabledError } from './check-submission.service';
import { AnonymousSubmission, Challenge } from './models';
import { PowService, UnsupportedChallengeError } from './pow/pow.service';

const target = { repository: 'github.com/acme-labs/fast-json', ref: 'main', refType: 'branch' as const };

function apiError(code: string, status: number): ApiError {
  return ApiError.fromHttpError(new HttpErrorResponse({ status, error: problem(code, status) }));
}

function challenge(n: number): Challenge {
  return { challenge: `chal-${n}`, algorithm: 'sha256-leading-zero-bits', difficulty: 4, expiresAt: '' };
}

describe('CheckSubmissionService', () => {
  let api: {
    getInfo: ReturnType<typeof vi.fn>;
    submitCheck: ReturnType<typeof vi.fn>;
    createChallenge: ReturnType<typeof vi.fn>;
  };
  let pow: { solve: ReturnType<typeof vi.fn>; assertSupported: ReturnType<typeof vi.fn> };
  let service: CheckSubmissionService;
  const accepted = { disposition: 'created', request: checkRequest() };

  function setup(...modes: AnonymousSubmission[]) {
    let call = 0;
    api = {
      getInfo: vi.fn(async () =>
        serverInfo({ access: { anonymousRead: true, anonymousSubmission: modes[Math.min(call++, modes.length - 1)] } }),
      ),
      submitCheck: vi.fn(),
      createChallenge: vi.fn(),
    };
    let solved = 0;
    pow = {
      assertSupported: vi.fn(),
      solve: vi.fn(async (c: Challenge) => ({ challenge: c.challenge, nonce: String(++solved) })),
    };
    TestBed.configureTestingModule({
      providers: [
        { provide: ApiService, useValue: api },
        { provide: PowService, useValue: pow },
      ],
    });
    service = TestBed.inject(CheckSubmissionService);
  }

  it('open mode: submits exactly the target without a proof', async () => {
    setup('open');
    api.submitCheck.mockResolvedValue(accepted);
    await expect(service.submit(target)).resolves.toBe(accepted);
    expect(api.submitCheck).toHaveBeenCalledWith({ ...target, proof: null });
    expect(api.createChallenge).not.toHaveBeenCalled();
  });

  it('proof_of_work mode: obtains a challenge, solves it and sends the proof', async () => {
    setup('proof_of_work');
    api.createChallenge.mockResolvedValue(challenge(1));
    api.submitCheck.mockResolvedValue(accepted);
    const phases: string[] = [];
    await service.submit(target, { onPhase: (p) => phases.push(p) });
    expect(pow.solve).toHaveBeenCalledTimes(1);
    expect(api.submitCheck).toHaveBeenCalledWith({ ...target, proof: { challenge: 'chal-1', nonce: '1' } });
    expect(phases).toEqual(['challenge', 'solving', 'submitting']);
  });

  it('challenge_invalid: gets a new challenge and retries once, then gives up', async () => {
    setup('proof_of_work');
    api.createChallenge.mockResolvedValueOnce(challenge(1)).mockResolvedValueOnce(challenge(2));
    api.submitCheck
      .mockRejectedValueOnce(apiError('challenge_invalid', 403))
      .mockRejectedValueOnce(apiError('challenge_invalid', 403));
    const err = await service.submit(target).catch((e: unknown) => e);
    expect((err as ApiError).code).toBe('challenge_invalid');
    expect(api.createChallenge).toHaveBeenCalledTimes(2);
    expect(api.submitCheck).toHaveBeenCalledTimes(2);
    expect(api.submitCheck.mock.calls[1][0].proof.challenge).toBe('chal-2');
  });

  it('challenge_required: refreshes /info, obtains a challenge and retries once', async () => {
    setup('open', 'proof_of_work');
    api.createChallenge.mockResolvedValue(challenge(1));
    api.submitCheck.mockRejectedValueOnce(apiError('challenge_required', 403)).mockResolvedValueOnce(accepted);
    await expect(service.submit(target)).resolves.toBe(accepted);
    expect(api.getInfo).toHaveBeenCalledTimes(2);
    expect(api.submitCheck.mock.calls[0][0].proof).toBeNull();
    expect(api.submitCheck.mock.calls[1][0].proof).toEqual({ challenge: 'chal-1', nonce: '1' });
  });

  it('disabled mode: never posts', async () => {
    setup('disabled');
    await expect(service.submit(target)).rejects.toBeInstanceOf(SubmissionDisabledError);
    expect(api.submitCheck).not.toHaveBeenCalled();
  });

  it('unknown future mode is treated as disabled', async () => {
    setup('captcha_xyz' as AnonymousSubmission);
    await expect(service.submit(target)).rejects.toBeInstanceOf(SubmissionDisabledError);
  });

  it('anonymous_submission_disabled: refreshes /info and reports "disabled"', async () => {
    setup('open', 'disabled');
    api.submitCheck.mockRejectedValueOnce(apiError('anonymous_submission_disabled', 403));
    await expect(service.submit(target)).rejects.toBeInstanceOf(SubmissionDisabledError);
    expect(api.getInfo).toHaveBeenCalledTimes(2);
  });

  it('challenge endpoint 404 (mode changed to open): submits without proof', async () => {
    setup('proof_of_work', 'open');
    api.createChallenge.mockRejectedValueOnce(apiError('not_found', 404));
    api.submitCheck.mockResolvedValue(accepted);
    await service.submit(target);
    expect(api.submitCheck).toHaveBeenCalledWith({ ...target, proof: null });
  });

  it('unknown algorithm: does not submit', async () => {
    setup('proof_of_work');
    api.createChallenge.mockResolvedValue({ ...challenge(1), algorithm: 'other' });
    pow.assertSupported.mockImplementation(() => {
      throw new UnsupportedChallengeError('nope');
    });
    await expect(service.submit(target)).rejects.toBeInstanceOf(UnsupportedChallengeError);
    expect(api.submitCheck).not.toHaveBeenCalled();
  });

  it('checks_unavailable: refreshes /info and rethrows without retrying', async () => {
    setup('proof_of_work');
    api.createChallenge.mockResolvedValue(challenge(1));
    api.submitCheck.mockRejectedValueOnce(apiError('checks_unavailable', 503));
    const err = await service.submit(target).catch((e: unknown) => e);
    expect((err as ApiError).code).toBe('checks_unavailable');
    expect(api.submitCheck).toHaveBeenCalledTimes(1);
    expect(api.getInfo).toHaveBeenCalledTimes(2);
  });

  it('passes quota and queue errors through unchanged', async () => {
    setup('open');
    api.submitCheck.mockRejectedValueOnce(apiError('queue_full', 503));
    const err = await service.submit(target).catch((e: unknown) => e);
    expect((err as ApiError).code).toBe('queue_full');
    expect(api.submitCheck).toHaveBeenCalledTimes(1);
  });
});

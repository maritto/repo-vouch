import { Injectable, inject } from '@angular/core';
import { ApiError } from './api-error';
import { ApiService } from './api.service';
import { InfoService } from './info.service';
import { InputRefType, ProofOfWork, SubmitCheckResponse } from './models';
import { PowService } from './pow/pow.service';
import { ReviewModelsService } from './review-models.service';

/** The instance does not accept anonymous check requests (api-web.md 3.1). */
export class SubmissionDisabledError extends Error {
  constructor() {
    super('Anonymous check requests are disabled on this instance.');
    this.name = 'SubmissionDisabledError';
  }
}

export type SubmissionPhase = 'challenge' | 'solving' | 'submitting';

export interface SubmitTarget {
  repository: string;
  ref?: string | null;
  refType?: InputRefType | null;
  /** Model IDs; omitted when only the default model is selected (api-web.md 5.3). */
  models?: string[] | null;
}

export interface SubmitHooks {
  onPhase?: (phase: SubmissionPhase) => void;
  onProgress?: (hashes: number, difficulty: number) => void;
  signal?: AbortSignal;
}

/**
 * Implements the website's submission flow (api-web.md 5.3):
 * 1. respect `access.anonymousSubmission`;
 * 2. in `proof_of_work` mode obtain a challenge (5.7), solve it in a Web Worker and send it;
 * 3. `challenge_required`: refresh /info, obtain a challenge, retry once;
 *    `challenge_invalid`: obtain a new challenge, retry once;
 *    `anonymous_submission_disabled`: refresh /info and report "disabled";
 *    `checks_unavailable`: refresh /info and rethrow, no retry;
 *    `unknown_model`: reload the model list and rethrow, no retry.
 * Quota (`429 checks`) and `503 queue_full` errors are returned to the caller unchanged.
 */
@Injectable({ providedIn: 'root' })
export class CheckSubmissionService {
  private readonly api = inject(ApiService);
  private readonly info = inject(InfoService);
  private readonly pow = inject(PowService);
  private readonly models = inject(ReviewModelsService);

  async submit(target: SubmitTarget, hooks: SubmitHooks = {}): Promise<SubmitCheckResponse> {
    await this.info.ensure();
    let mode = this.info.submissionMode();
    let retriedRequired = false;
    let retriedInvalid = false;

    for (;;) {
      if (mode === 'disabled' || mode === null) {
        throw new SubmissionDisabledError();
      }
      let proof: ProofOfWork | null = null;
      if (mode === 'proof_of_work') {
        const solved = await this.obtainProof(hooks);
        if (solved === 'mode_changed') {
          await this.info.refresh();
          mode = this.info.submissionMode();
          if (mode === 'proof_of_work') {
            // The server says PoW but refuses challenges: nothing sensible left to do.
            throw new SubmissionDisabledError();
          }
          continue;
        }
        proof = solved;
      }

      hooks.onPhase?.('submitting');
      try {
        return await this.api.submitCheck({ ...target, proof });
      } catch (e) {
        const err = ApiError.fromHttpError(e);
        switch (err.code) {
          case 'anonymous_submission_disabled':
            await this.info.refresh().catch(() => undefined);
            throw new SubmissionDisabledError();
          case 'checks_unavailable':
            await this.info.refresh().catch(() => undefined);
            throw err;
          case 'unknown_model':
            await this.models.reload();
            throw err;
          case 'challenge_required':
            if (retriedRequired) throw err;
            retriedRequired = true;
            await this.info.refresh().catch(() => undefined);
            // The server demands a proof whatever /info says now.
            mode = 'proof_of_work';
            continue;
          case 'challenge_invalid':
            if (retriedInvalid) throw err;
            retriedInvalid = true;
            continue;
          default:
            throw err;
        }
      }
    }
  }

  /** Returns the proof, or 'mode_changed' when the server no longer issues challenges (404). */
  private async obtainProof(hooks: SubmitHooks): Promise<ProofOfWork | 'mode_changed'> {
    hooks.onPhase?.('challenge');
    let challenge;
    try {
      challenge = await this.api.createChallenge();
    } catch (e) {
      const err = ApiError.fromHttpError(e);
      if (err.status === 404) {
        return 'mode_changed';
      }
      throw err;
    }
    this.pow.assertSupported(challenge);
    hooks.onPhase?.('solving');
    return this.pow.solve(challenge, {
      signal: hooks.signal,
      onProgress: (h) => hooks.onProgress?.(h, challenge.difficulty),
    });
  }
}

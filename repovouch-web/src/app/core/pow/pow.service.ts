import { Injectable, InjectionToken, inject } from '@angular/core';
import { Challenge, ProofOfWork } from '../models';
import {
  CHALLENGE_PATTERN,
  MAX_DIFFICULTY,
  MIN_DIFFICULTY,
  POW_ALGORITHM,
  PowSearcher,
  PowSolveMessage,
  PowWorkerMessage,
} from './pow-solver';

/** Minimal worker surface, so tests can supply a fake. */
export interface PowWorkerLike {
  onmessage: ((ev: MessageEvent<PowWorkerMessage>) => void) | null;
  onerror: ((ev: ErrorEvent) => void) | null;
  postMessage(msg: PowSolveMessage): void;
  terminate(): void;
}

/** Creates the solver worker, or returns null when Web Workers are unavailable. */
export const POW_WORKER_FACTORY = new InjectionToken<() => PowWorkerLike | null>(
  'POW_WORKER_FACTORY',
  {
    providedIn: 'root',
    factory: () => () => {
      if (typeof Worker === 'undefined') {
        return null;
      }
      try {
        return new Worker(new URL('./pow.worker', import.meta.url), {
          type: 'module',
        }) as unknown as PowWorkerLike;
      } catch {
        return null;
      }
    },
  },
);

/** The challenge uses an algorithm or parameters this website does not implement (api-web.md 3.3). */
export class UnsupportedChallengeError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'UnsupportedChallengeError';
  }
}

export class PowAbortedError extends Error {
  constructor() {
    super('Proof of work cancelled');
    this.name = 'PowAbortedError';
  }
}

export interface SolveOptions {
  onProgress?: (hashes: number) => void;
  signal?: AbortSignal;
}

/** Hashes per main-thread slice in the fallback path (keeps the UI responsive). */
const FALLBACK_SLICE = 20_000;

@Injectable({ providedIn: 'root' })
export class PowService {
  private readonly createWorker = inject(POW_WORKER_FACTORY);

  /** Throws {@link UnsupportedChallengeError} if the website cannot solve this challenge. */
  assertSupported(c: Challenge): void {
    if (c.algorithm !== POW_ALGORITHM) {
      throw new UnsupportedChallengeError(`Unsupported proof-of-work algorithm '${c.algorithm}'.`);
    }
    if (!Number.isInteger(c.difficulty) || c.difficulty < MIN_DIFFICULTY || c.difficulty > MAX_DIFFICULTY) {
      throw new UnsupportedChallengeError(`Unsupported proof-of-work difficulty ${c.difficulty}.`);
    }
    if (typeof c.challenge !== 'string' || !CHALLENGE_PATTERN.test(c.challenge)) {
      throw new UnsupportedChallengeError('Malformed proof-of-work challenge.');
    }
  }

  async solve(c: Challenge, opts: SolveOptions = {}): Promise<ProofOfWork> {
    this.assertSupported(c);
    if (opts.signal?.aborted) {
      throw new PowAbortedError();
    }
    const worker = this.createWorker();
    const nonce = worker
      ? await this.solveInWorker(worker, c, opts).catch((e: unknown) => {
          if (e instanceof PowAbortedError) throw e;
          // Worker failed to load (e.g. blocked by a CSP); fall back to the main thread.
          return this.solveOnMainThread(c, opts);
        })
      : await this.solveOnMainThread(c, opts);
    return { challenge: c.challenge, nonce };
  }

  private solveInWorker(worker: PowWorkerLike, c: Challenge, opts: SolveOptions): Promise<string> {
    return new Promise<string>((resolve, reject) => {
      const finish = () => {
        worker.onmessage = null;
        worker.onerror = null;
        worker.terminate();
        opts.signal?.removeEventListener('abort', onAbort);
      };
      const onAbort = () => {
        finish();
        reject(new PowAbortedError());
      };
      opts.signal?.addEventListener('abort', onAbort, { once: true });
      worker.onmessage = (ev) => {
        const msg = ev.data;
        if (msg.type === 'progress') {
          opts.onProgress?.(msg.hashes);
        } else if (msg.type === 'solved') {
          opts.onProgress?.(msg.hashes);
          finish();
          resolve(msg.nonce);
        } else {
          finish();
          reject(new Error(msg.message));
        }
      };
      worker.onerror = (ev) => {
        ev.preventDefault?.();
        finish();
        reject(new Error(ev.message || 'Proof-of-work worker failed'));
      };
      worker.postMessage({ type: 'solve', challenge: c.challenge, difficulty: c.difficulty });
    });
  }

  private async solveOnMainThread(c: Challenge, opts: SolveOptions): Promise<string> {
    const searcher = new PowSearcher(c.challenge, c.difficulty);
    let next = 0;
    let total = 0;
    for (;;) {
      if (opts.signal?.aborted) {
        throw new PowAbortedError();
      }
      const r = searcher.search(next, FALLBACK_SLICE);
      total += r.hashes;
      opts.onProgress?.(total);
      if (r.nonce !== null) {
        return String(r.nonce);
      }
      next = r.next;
      if (next >= Number.MAX_SAFE_INTEGER) {
        throw new Error('nonce space exhausted');
      }
      await new Promise((resolve) => setTimeout(resolve, 0));
    }
  }
}

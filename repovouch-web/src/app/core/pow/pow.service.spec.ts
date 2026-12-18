import { TestBed } from '@angular/core/testing';
import { Challenge } from '../models';
import { PowSolveMessage, verifyProof } from './pow-solver';
import {
  POW_WORKER_FACTORY,
  PowAbortedError,
  PowService,
  PowWorkerLike,
  UnsupportedChallengeError,
} from './pow.service';

function challenge(overrides: Partial<Challenge> = {}): Challenge {
  return {
    challenge: 'test-challenge',
    algorithm: 'sha256-leading-zero-bits',
    difficulty: 8,
    expiresAt: '2026-12-13T10:05:00Z',
    ...overrides,
  };
}

class FakeWorker implements PowWorkerLike {
  onmessage: PowWorkerLike['onmessage'] = null;
  onerror: PowWorkerLike['onerror'] = null;
  posted: PowSolveMessage[] = [];
  terminated = false;
  postMessage(msg: PowSolveMessage): void {
    this.posted.push(msg);
  }
  terminate(): void {
    this.terminated = true;
  }
  emit(data: unknown): void {
    this.onmessage?.({ data } as MessageEvent);
  }
}

describe('PowService', () => {
  function setup(factory: () => PowWorkerLike | null): PowService {
    TestBed.configureTestingModule({ providers: [{ provide: POW_WORKER_FACTORY, useValue: factory }] });
    return TestBed.inject(PowService);
  }

  it('rejects unknown algorithms so the UI can show the "disabled" explanation', async () => {
    const pow = setup(() => null);
    await expect(pow.solve(challenge({ algorithm: 'argon2id' }))).rejects.toBeInstanceOf(
      UnsupportedChallengeError,
    );
    await expect(pow.solve(challenge({ difficulty: 40 }))).rejects.toBeInstanceOf(
      UnsupportedChallengeError,
    );
    await expect(pow.solve(challenge({ challenge: 'bad challenge!' }))).rejects.toBeInstanceOf(
      UnsupportedChallengeError,
    );
  });

  it('solves on the main thread when Web Workers are unavailable', async () => {
    const pow = setup(() => null);
    const progress: number[] = [];
    const proof = await pow.solve(challenge(), { onProgress: (h) => progress.push(h) });
    expect(proof).toEqual({ challenge: 'test-challenge', nonce: '44' });
    expect(verifyProof(proof.challenge, proof.nonce, 8)).toBe(true);
    expect(progress.at(-1)).toBe(45);
  });

  it('delegates to the worker, forwards progress and terminates it afterwards', async () => {
    const worker = new FakeWorker();
    const pow = setup(() => worker);
    const progress: number[] = [];
    const p = pow.solve(challenge({ difficulty: 18 }), { onProgress: (h) => progress.push(h) });
    expect(worker.posted).toEqual([{ type: 'solve', challenge: 'test-challenge', difficulty: 18 }]);
    worker.emit({ type: 'progress', hashes: 50000 });
    worker.emit({ type: 'solved', nonce: '184467', hashes: 184468 });
    await expect(p).resolves.toEqual({ challenge: 'test-challenge', nonce: '184467' });
    expect(progress).toEqual([50000, 184468]);
    expect(worker.terminated).toBe(true);
  });

  it('falls back to the main thread when the worker fails to load', async () => {
    const worker = new FakeWorker();
    const pow = setup(() => worker);
    const p = pow.solve(challenge());
    worker.onerror?.({ message: 'blocked by CSP', preventDefault: () => undefined } as ErrorEvent);
    await expect(p).resolves.toEqual({ challenge: 'test-challenge', nonce: '44' });
    expect(worker.terminated).toBe(true);
  });

  // Runs only where Web Workers exist (the headless-Chrome run); jsdom has no Worker.
  it.runIf(typeof Worker !== 'undefined')('solves in a real Web Worker', async () => {
    TestBed.configureTestingModule({});
    const pow = TestBed.inject(PowService);
    const factory = TestBed.inject(POW_WORKER_FACTORY);
    const probe = factory();
    expect(probe).not.toBeNull();
    probe?.terminate();
    const proof = await pow.solve(challenge({ challenge: 'v1.1797156300.kq3ZxF0v8mT2bN7c.Yb2m9QeX4sHk0TzLw7RrVg', difficulty: 12 }));
    expect(proof.nonce).toBe('4404');
  });

  it('can be cancelled', async () => {
    const worker = new FakeWorker();
    const pow = setup(() => worker);
    const ctrl = new AbortController();
    const p = pow.solve(challenge({ difficulty: 30 }), { signal: ctrl.signal });
    ctrl.abort();
    await expect(p).rejects.toBeInstanceOf(PowAbortedError);
    expect(worker.terminated).toBe(true);
  });
});

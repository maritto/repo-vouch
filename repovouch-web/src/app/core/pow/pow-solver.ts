/**
 * Proof-of-work solving for algorithm `sha256-leading-zero-bits` (api-web.md 3.3):
 * find the smallest decimal nonce n = 0, 1, 2, ... such that
 * SHA-256(UTF-8(challenge + ":" + n)) has at least `difficulty` leading zero bits.
 *
 * DOM-free: shared by the Web Worker and the main-thread fallback.
 */
import { PrefixedSha256, leadingZeroBits, leadingZeroBitsOfState, sha256, utf8 } from './sha256';

export const POW_ALGORITHM = 'sha256-leading-zero-bits';
export const MIN_DIFFICULTY = 1;
export const MAX_DIFFICULTY = 32;
/** Nonce regex from the contract: `^(0|[1-9][0-9]{0,18})$`. */
export const NONCE_PATTERN = /^(0|[1-9][0-9]{0,18})$/;
/** Challenge charset and length from the contract. */
export const CHALLENGE_PATTERN = /^[A-Za-z0-9._-]{1,512}$/;

export interface SearchResult {
  /** The solution, or null if none was found in the searched range. */
  nonce: number | null;
  /** Hashes computed in this call. */
  hashes: number;
  /** First nonce not yet tried. */
  next: number;
}

/** Stateful searcher; call {@link search} repeatedly with chunks to stay responsive. */
export class PowSearcher {
  private readonly hasher: PrefixedSha256;

  constructor(
    challenge: string,
    readonly difficulty: number,
  ) {
    if (!Number.isInteger(difficulty) || difficulty < MIN_DIFFICULTY || difficulty > MAX_DIFFICULTY) {
      throw new RangeError(`difficulty must be an integer from ${MIN_DIFFICULTY} to ${MAX_DIFFICULTY}`);
    }
    this.hasher = new PrefixedSha256(utf8(`${challenge}:`));
  }

  search(from: number, count: number): SearchResult {
    const d = this.difficulty;
    const end = Math.min(from + count, Number.MAX_SAFE_INTEGER);
    for (let n = from; n < end; n++) {
      if (leadingZeroBitsOfState(this.hasher.hashState(String(n))) >= d) {
        return { nonce: n, hashes: n - from + 1, next: n + 1 };
      }
    }
    return { nonce: null, hashes: end - from, next: end };
  }
}

/** Synchronous full solve. Use only in workers or tests (it blocks the calling thread). */
export function solveSync(challenge: string, difficulty: number, chunk = 100_000): string {
  const searcher = new PowSearcher(challenge, difficulty);
  let next = 0;
  for (;;) {
    const r = searcher.search(next, chunk);
    if (r.nonce !== null) {
      return String(r.nonce);
    }
    next = r.next;
    if (next >= Number.MAX_SAFE_INTEGER) {
      throw new Error('nonce space exhausted');
    }
  }
}

/** Independent check with the plain SHA-256 (used by tests and as a sanity check). */
export function verifyProof(challenge: string, nonce: string, difficulty: number): boolean {
  if (!NONCE_PATTERN.test(nonce)) {
    return false;
  }
  return leadingZeroBits(sha256(utf8(`${challenge}:${nonce}`))) >= difficulty;
}

/** Expected number of hashes for a difficulty (2^difficulty). */
export function expectedHashes(difficulty: number): number {
  return 2 ** difficulty;
}

// Worker message protocol ----------------------------------------------------

export interface PowSolveMessage {
  type: 'solve';
  challenge: string;
  difficulty: number;
}

export type PowWorkerMessage =
  | { type: 'progress'; hashes: number }
  | { type: 'solved'; nonce: string; hashes: number }
  | { type: 'error'; message: string };

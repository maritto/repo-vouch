import { NONCE_PATTERN, PowSearcher, solveSync, verifyProof } from './pow-solver';

const DOC_CHALLENGE = 'v1.1797156300.kq3ZxF0v8mT2bN7c.Yb2m9QeX4sHk0TzLw7RrVg';

describe('proof-of-work solver (sha256-leading-zero-bits)', () => {
  it('finds the smallest nonce (cross-checked with Node crypto)', () => {
    expect(solveSync(DOC_CHALLENGE, 12)).toBe('4404');
    expect(solveSync('test-challenge', 8)).toBe('44');
    // Prefix longer than one SHA-256 block exercises the midstate path.
    expect(solveSync('x'.repeat(100), 10)).toBe('123');
  });

  it('produces proofs that verify with an independent hash and the contract nonce format', () => {
    for (const d of [1, 4, 9, 14]) {
      const nonce = solveSync(`chal.${d}`, d);
      expect(NONCE_PATTERN.test(nonce)).toBe(true);
      expect(verifyProof(`chal.${d}`, nonce, d)).toBe(true);
    }
  });

  it('every smaller nonce fails (no off-by-one in chunking)', () => {
    const nonce = Number(solveSync('test-challenge', 8, 7));
    for (let n = 0; n < nonce; n++) {
      expect(verifyProof('test-challenge', String(n), 8)).toBe(false);
    }
  });

  it('reports progress and resumes from `next`', () => {
    const s = new PowSearcher(DOC_CHALLENGE, 12);
    const first = s.search(0, 1000);
    expect(first).toEqual({ nonce: null, hashes: 1000, next: 1000 });
    let next = first.next;
    let found: number | null = null;
    while (found === null) {
      const r = s.search(next, 1000);
      found = r.nonce;
      next = r.next;
    }
    expect(found).toBe(4404);
  });

  it('rejects difficulties outside 1..32', () => {
    expect(() => new PowSearcher('c', 0)).toThrow(RangeError);
    expect(() => new PowSearcher('c', 33)).toThrow(RangeError);
    expect(() => new PowSearcher('c', 2.5)).toThrow(RangeError);
  });

  it('verifyProof rejects nonces with leading zeros or signs', () => {
    expect(verifyProof('test-challenge', '044', 8)).toBe(false);
    expect(verifyProof('test-challenge', '-1', 1)).toBe(false);
    expect(verifyProof('test-challenge', '44', 8)).toBe(true);
  });
});

/**
 * Small synchronous SHA-256 (FIPS 180-4) used for the proof-of-work puzzle (api-web.md 3.3).
 *
 * Why not `crypto.subtle.digest`? It is asynchronous: at difficulty 18 the solver needs
 * ~260,000 hashes and a promise round-trip per hash dominates the cost. A synchronous
 * implementation with a precomputed "midstate" for the constant challenge prefix is several
 * times faster. This file must stay free of DOM APIs: it also runs inside the Web Worker.
 */

const K = Uint32Array.from([
  0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
  0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
  0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
  0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
  0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
  0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
  0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
  0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
]);

const IV = Uint32Array.from([
  0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19,
]);

/** Processes one 64-byte block of `bytes` starting at `off` into `state`. `w` is scratch (64 words). */
function compress(state: Uint32Array, bytes: Uint8Array, off: number, w: Uint32Array): void {
  for (let i = 0; i < 16; i++) {
    const j = off + i * 4;
    w[i] = (bytes[j] << 24) | (bytes[j + 1] << 16) | (bytes[j + 2] << 8) | bytes[j + 3];
  }
  for (let i = 16; i < 64; i++) {
    const x = w[i - 15];
    const y = w[i - 2];
    const s0 = ((x >>> 7) | (x << 25)) ^ ((x >>> 18) | (x << 14)) ^ (x >>> 3);
    const s1 = ((y >>> 17) | (y << 15)) ^ ((y >>> 19) | (y << 13)) ^ (y >>> 10);
    w[i] = (w[i - 16] + s0 + w[i - 7] + s1) | 0;
  }
  let a = state[0];
  let b = state[1];
  let c = state[2];
  let d = state[3];
  let e = state[4];
  let f = state[5];
  let g = state[6];
  let h = state[7];
  for (let i = 0; i < 64; i++) {
    const s1 = ((e >>> 6) | (e << 26)) ^ ((e >>> 11) | (e << 21)) ^ ((e >>> 25) | (e << 7));
    const ch = (e & f) ^ (~e & g);
    const t1 = (h + s1 + ch + K[i] + w[i]) | 0;
    const s0 = ((a >>> 2) | (a << 30)) ^ ((a >>> 13) | (a << 19)) ^ ((a >>> 22) | (a << 10));
    const maj = (a & b) ^ (a & c) ^ (b & c);
    const t2 = (s0 + maj) | 0;
    h = g;
    g = f;
    f = e;
    e = (d + t1) | 0;
    d = c;
    c = b;
    b = a;
    a = (t1 + t2) | 0;
  }
  state[0] += a;
  state[1] += b;
  state[2] += c;
  state[3] += d;
  state[4] += e;
  state[5] += f;
  state[6] += g;
  state[7] += h;
}

function writeBitLength(buf: Uint8Array, end: number, byteLength: number): void {
  const bits = byteLength * 8;
  const hi = Math.floor(bits / 0x100000000);
  const lo = bits >>> 0;
  buf[end - 8] = hi >>> 24;
  buf[end - 7] = (hi >>> 16) & 0xff;
  buf[end - 6] = (hi >>> 8) & 0xff;
  buf[end - 5] = hi & 0xff;
  buf[end - 4] = lo >>> 24;
  buf[end - 3] = (lo >>> 16) & 0xff;
  buf[end - 2] = (lo >>> 8) & 0xff;
  buf[end - 1] = lo & 0xff;
}

function stateToBytes(state: Uint32Array): Uint8Array {
  const out = new Uint8Array(32);
  for (let i = 0; i < 8; i++) {
    out[i * 4] = state[i] >>> 24;
    out[i * 4 + 1] = (state[i] >>> 16) & 0xff;
    out[i * 4 + 2] = (state[i] >>> 8) & 0xff;
    out[i * 4 + 3] = state[i] & 0xff;
  }
  return out;
}

/** SHA-256 of arbitrary bytes. */
export function sha256(message: Uint8Array): Uint8Array {
  const len = message.length;
  const padded = new Uint8Array(Math.ceil((len + 9) / 64) * 64);
  padded.set(message);
  padded[len] = 0x80;
  writeBitLength(padded, padded.length, len);
  const state = IV.slice();
  const w = new Uint32Array(64);
  for (let off = 0; off < padded.length; off += 64) {
    compress(state, padded, off, w);
  }
  return stateToBytes(state);
}

export function utf8(text: string): Uint8Array {
  return new TextEncoder().encode(text);
}

export function toHex(bytes: Uint8Array): string {
  let s = '';
  for (const b of bytes) {
    s += b.toString(16).padStart(2, '0');
  }
  return s;
}

/** Leading zero bits of a digest, counting from the most significant bit of the first byte. */
export function leadingZeroBits(digest: Uint8Array): number {
  let bits = 0;
  for (const byte of digest) {
    if (byte === 0) {
      bits += 8;
      continue;
    }
    return bits + Math.clz32(byte) - 24;
  }
  return bits;
}

/** Leading zero bits of a big-endian state (equivalent to {@link leadingZeroBits} of its bytes). */
export function leadingZeroBitsOfState(state: Uint32Array): number {
  let bits = 0;
  for (let i = 0; i < 8; i++) {
    if (state[i] === 0) {
      bits += 32;
      continue;
    }
    return bits + Math.clz32(state[i]);
  }
  return bits;
}

/**
 * Hashes `prefix + suffix` many times with a fixed prefix. Full 64-byte blocks of the prefix
 * are compressed once (the "midstate"); each call only processes the last one or two blocks.
 * Suffixes must be ASCII and at most 32 characters (decimal nonces have at most 19).
 */
export class PrefixedSha256 {
  private readonly mid = IV.slice();
  private readonly rest: Uint8Array;
  private readonly prefixLength: number;
  private readonly buf = new Uint8Array(192);
  private readonly w = new Uint32Array(64);
  private readonly state = new Uint32Array(8);

  constructor(prefix: Uint8Array) {
    const full = prefix.length - (prefix.length % 64);
    for (let off = 0; off < full; off += 64) {
      compress(this.mid, prefix, off, this.w);
    }
    this.rest = prefix.slice(full);
    this.prefixLength = prefix.length;
  }

  /** Returns the internal state words (valid until the next call). */
  hashState(asciiSuffix: string): Uint32Array {
    const n = asciiSuffix.length;
    if (n > 32) {
      throw new RangeError('suffix too long');
    }
    const buf = this.buf;
    const restLen = this.rest.length;
    const used = restLen + n;
    const end = used + 9 <= 64 ? 64 : 128;
    buf.fill(0, 0, end);
    buf.set(this.rest, 0);
    for (let i = 0; i < n; i++) {
      buf[restLen + i] = asciiSuffix.charCodeAt(i);
    }
    buf[used] = 0x80;
    writeBitLength(buf, end, this.prefixLength + n);
    const st = this.state;
    st.set(this.mid);
    compress(st, buf, 0, this.w);
    if (end === 128) {
      compress(st, buf, 64, this.w);
    }
    return st;
  }

  hash(asciiSuffix: string): Uint8Array {
    return stateToBytes(this.hashState(asciiSuffix));
  }
}

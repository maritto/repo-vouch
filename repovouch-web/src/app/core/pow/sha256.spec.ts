import { PrefixedSha256, leadingZeroBits, leadingZeroBitsOfState, sha256, toHex, utf8 } from './sha256';

describe('sha256', () => {
  it('matches the FIPS 180-4 / NIST test vectors', () => {
    expect(toHex(sha256(utf8('')))).toBe(
      'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855',
    );
    expect(toHex(sha256(utf8('abc')))).toBe(
      'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad',
    );
    expect(toHex(sha256(utf8('abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq')))).toBe(
      '248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1',
    );
  });

  it('handles multi-block input (value computed with Node crypto)', () => {
    expect(toHex(sha256(utf8('a'.repeat(1000))))).toBe(
      '41edece42d63e8d9bf515a9ba6932e1c20cbc9f5a5d134645adb5db1b9737ea3',
    );
  });

  it('PrefixedSha256 (midstate) equals plain SHA-256 for every prefix length around block edges', () => {
    const suffixes = ['0', '7', '123456', '9007199254740991'];
    for (const len of [0, 1, 45, 54, 55, 56, 63, 64, 65, 100, 119, 127, 128, 200, 513]) {
      const prefix = 'p'.repeat(len);
      const hasher = new PrefixedSha256(utf8(prefix));
      for (const s of suffixes) {
        expect(toHex(hasher.hash(s)), `len=${len} suffix=${s}`).toBe(toHex(sha256(utf8(prefix + s))));
      }
    }
  });

  it('counts leading zero bits from the most significant bit of the first byte', () => {
    expect(leadingZeroBits(new Uint8Array([0x80]))).toBe(0);
    expect(leadingZeroBits(new Uint8Array([0x01]))).toBe(7);
    expect(leadingZeroBits(new Uint8Array([0x00, 0x40]))).toBe(9);
    expect(leadingZeroBits(new Uint8Array([0, 0, 0, 0]))).toBe(32);
    expect(leadingZeroBitsOfState(Uint32Array.from([0x0000ffff, 1]))).toBe(16);
    expect(leadingZeroBitsOfState(Uint32Array.from([0, 0x80000000]))).toBe(32);
  });
});

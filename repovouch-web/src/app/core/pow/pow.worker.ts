/// <reference lib="webworker" />

import { PowSearcher, PowSolveMessage, PowWorkerMessage } from './pow-solver';

/** Hashes per progress report. */
const CHUNK = 50_000;

addEventListener('message', ({ data }: MessageEvent<PowSolveMessage>) => {
  if (!data || data.type !== 'solve') {
    return;
  }
  const send = (msg: PowWorkerMessage) => postMessage(msg);
  try {
    const searcher = new PowSearcher(data.challenge, data.difficulty);
    let next = 0;
    let total = 0;
    // A dedicated worker thread may loop; the page cancels by terminating the worker.
    for (;;) {
      const r = searcher.search(next, CHUNK);
      total += r.hashes;
      if (r.nonce !== null) {
        send({ type: 'solved', nonce: String(r.nonce), hashes: total });
        return;
      }
      next = r.next;
      if (next >= Number.MAX_SAFE_INTEGER) {
        send({ type: 'error', message: 'nonce space exhausted' });
        return;
      }
      send({ type: 'progress', hashes: total });
    }
  } catch (e) {
    send({ type: 'error', message: e instanceof Error ? e.message : String(e) });
  }
});

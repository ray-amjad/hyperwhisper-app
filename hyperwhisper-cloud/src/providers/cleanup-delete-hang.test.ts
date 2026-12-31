// A vendor DELETE that hangs must not hold back a finished transcript, and must
// still be sent, in order, and waited for by a shutdown.
import { afterEach, beforeEach, describe, expect, test } from 'bun:test';
import { drainBackgroundWork } from '../lib/background-work';
import { stubEnv } from '../test-support/env';
import { transcribeWithAssemblyAI } from './assemblyai';
import { transcribeWithSoniox } from './soniox';

const AUDIO = new ArrayBuffer(48_000);
const originalFetch = globalThis.fetch;
let restoreEnv: Array<() => void> = [];
let deletes: string[] = [];
let releaseDeletes: () => void;

beforeEach(() => {
  const fakeKey = ['test', 'key'].join('-');
  restoreEnv = [stubEnv('SONIOX_API_KEY', fakeKey), stubEnv('ASSEMBLYAI_API_KEY', fakeKey)];
  deletes = [];
  const released = new Promise<void>((resolve) => { releaseDeletes = resolve; });
  globalThis.fetch = (async (input: RequestInfo | URL, init?: RequestInit) => {
    const { pathname } = new URL(String(input));
    const method = init?.method ?? 'GET';
    if (method === 'DELETE') {
      deletes.push(pathname);
      await released;
      return Response.json({});
    }
    if (pathname === '/v2/upload') return Response.json({ upload_url: 'https://cdn.invalid/x' });
    if (method === 'POST') return Response.json({ id: pathname === '/v1/files' ? 'file-1' : 'job-1' });
    return Response.json({ status: 'completed', text: 'hello world', audio_duration: 5, audio_duration_ms: 5_000 });
  }) as typeof fetch;
});

afterEach(async () => {
  releaseDeletes();
  await drainBackgroundWork(2_000);
  globalThis.fetch = originalFetch;
  for (const restore of restoreEnv) restore();
});

describe('a hung cleanup DELETE does not hold back the transcript', () => {
  test('Soniox', async () => {
    const startedAt = performance.now();
    const result = await transcribeWithSoniox(AUDIO, 'audio/wav', 'en');
    expect(result.text).toBe('hello world');
    // One 1 s poll plus the cleanup wait.
    expect(performance.now() - startedAt).toBeLessThan(4_000);

    // A shutdown sees the DELETE still running, and the file goes after the job.
    expect(deletes).toEqual(['/v1/transcriptions/job-1']);
    const drained = drainBackgroundWork(2_000);
    releaseDeletes();
    expect((await drained).vendor_cleanup).toBe(1);
    expect(deletes).toEqual(['/v1/transcriptions/job-1', '/v1/files/file-1']);
  }, 10_000);

  test('AssemblyAI', async () => {
    const startedAt = performance.now();
    // m4a with no language: the async job path.
    const result = await transcribeWithAssemblyAI(AUDIO, 'audio/mp4');
    expect(result.text).toBe('hello world');
    // One 2.5 s poll plus the cleanup wait.
    expect(performance.now() - startedAt).toBeLessThan(5_500);
    expect(deletes).toEqual(['/v2/transcript/job-1']);
  }, 10_000);
});

import { describe, expect, test } from 'bun:test';

import {
  CORS_HEADERS,
  errorResponse,
  fileTooLargeResponse,
  insufficientCreditsResponse,
  invalidContentTypeResponse,
  invalidLicenseResponse,
  jsonResponse,
  licenseRequiredResponse,
  missingContentLengthResponse,
  sizeLimitFields,
  sizeLimitWords,
} from './responses';
import {
  AZURE_MAI_MAX_BYTES,
  CREDITS_PER_MINUTE,
  GEMINI_INLINE_MAX_BYTES,
  GEMINI_TRANSCRIBE_INLINE_MAX_BYTES,
  GOOGLE_CHIRP_INLINE_MAX_BYTES,
  MAX_AUDIO_SIZE_BYTES,
  META_MUSE_MAX_BYTES,
  OPENAI_INLINE_MAX_BYTES,
  SONIOX_MAX_BYTES,
} from './constants';

// These are the entitlement and size refusals the native clients branch on.
// The status code, the `error` string and the numeric fields are a wire
// contract with macOS (`fileTooLargeContext`) and Windows
// (`RustCoreMapping.CreditContext` / `FileTooLargeContext`), so they are pinned
// here rather than left to a snapshot.

const MB = 1024 * 1024;

async function bodyOf(response: Response): Promise<Record<string, unknown>> {
  return (await response.json()) as Record<string, unknown>;
}

describe('errorResponse', () => {
  test('sets the status, the error/message pair and a JSON content type', async () => {
    const response = errorResponse(418, 'Teapot', 'Short and stout');

    expect(response.status).toBe(418);
    expect(response.headers.get('content-type')).toBe('application/json');
    expect(await bodyOf(response)).toEqual({ error: 'Teapot', message: 'Short and stout', code: 'teapot', docs: 'https://hyperwhisper.com/docs/cloud-errors#teapot' });
  });

  test('merges extra fields alongside error and message', async () => {
    const response = errorResponse(429, 'Rate limited', 'Slow down', { retry_after: 30 });

    expect(await bodyOf(response)).toEqual({
      error: 'Rate limited',
      message: 'Slow down',
      code: 'rate_limited',
      docs: 'https://hyperwhisper.com/docs/cloud-errors#rate_limited',
      retry_after: 30,
    });
  });

  test('carries the CORS headers', () => {
    const response = errorResponse(500, 'Boom', 'Upstream failed');

    for (const [name, value] of Object.entries(CORS_HEADERS)) {
      expect(response.headers.get(name)).toBe(value);
    }
  });
});

describe('jsonResponse', () => {
  test('answers 200 with the serialized payload and the CORS headers', async () => {
    const response = jsonResponse({ text: 'hello', duration: 1.5 });

    expect(response.status).toBe(200);
    expect(response.headers.get('content-type')).toBe('application/json');
    expect(response.headers.get('Access-Control-Allow-Origin')).toBe('*');
    expect(await bodyOf(response)).toEqual({ text: 'hello', duration: 1.5 });
  });

  test('adds caller-supplied headers, which is how the provider header is returned', () => {
    const response = jsonResponse({ text: '' }, { 'X-STT-Provider': 'deepgram' });

    expect(response.headers.get('X-STT-Provider')).toBe('deepgram');
    expect(response.headers.get('Access-Control-Allow-Origin')).toBe('*');
  });
});

describe('licence refusals', () => {
  test('a missing licence is a 401 the client can tell from an invalid one', async () => {
    const response = licenseRequiredResponse();

    expect(response.status).toBe(401);
    expect((await bodyOf(response))['error']).toBe('License required');
  });

  test('an invalid licence is a 401 with its own error string', async () => {
    const response = invalidLicenseResponse();

    expect(response.status).toBe(401);
    expect((await bodyOf(response))['error']).toBe('Invalid license');
  });

  test('the two 401s do not share an error string', async () => {
    const required = (await bodyOf(licenseRequiredResponse()))['error'];
    const invalid = (await bodyOf(invalidLicenseResponse()))['error'];

    expect(required).not.toBe(invalid);
  });
});

describe('insufficientCreditsResponse', () => {
  test('answers 402 with the raw balance and estimate, unrounded', async () => {
    const response = insufficientCreditsResponse(12.5, 30.2);

    expect(response.status).toBe(402);

    const body = await bodyOf(response);
    expect(body['error']).toBe('Insufficient credits');
    expect(body['credits_remaining']).toBe(12.5);
    expect(body['credits_per_minute']).toBe(CREDITS_PER_MINUTE);
  });

  test('floors the minutes it promises and ceils the minutes it demands', async () => {
    // Under-promise / over-demand: the client shows these to the user, so
    // neither number may flatter the balance.
    const body = await bodyOf(insufficientCreditsResponse(12.5, 30.2));

    expect(body['minutes_remaining']).toBe(Math.floor(12.5 / CREDITS_PER_MINUTE));
    expect(body['minutes_remaining']).toBe(7); // 12.5 / 1.67 = 7.49
    expect(body['minutes_required']).toBe(Math.ceil(30.2 / CREDITS_PER_MINUTE));
    expect(body['minutes_required']).toBe(19); // 30.2 / 1.67 = 18.08
  });

  test('reports 0 minutes remaining for a balance just short of a minute', async () => {
    const body = await bodyOf(insufficientCreditsResponse(CREDITS_PER_MINUTE - 0.1, 0.1));

    expect(body['minutes_remaining']).toBe(0);
  });

  test('never demands 0 minutes for a non-zero estimate', async () => {
    const body = await bodyOf(insufficientCreditsResponse(0, 0.1));

    expect(body['minutes_required']).toBe(1);
  });

  test('states both credit figures to one decimal place in the message', async () => {
    const body = await bodyOf(insufficientCreditsResponse(0.5, 6.3));

    expect(body['message']).toBe(
      'You have 0.5 credits remaining. This transcription requires approximately 6.3 credits.'
    );
  });
});

describe('size refusals', () => {
  test('an oversized audio file is a 413 with both size fields', async () => {
    const response = fileTooLargeResponse(3 * MB, 2 * MB);

    expect(response.status).toBe(413);

    const body = await bodyOf(response);
    expect(body['error']).toBe('File too large');
    expect(body['max_size_mb']).toBe(2);
    expect(body['actual_size_mb']).toBe(3);
  });

  test('reports the actual size to two decimals as a number, not a string', async () => {
    const body = await bodyOf(fileTooLargeResponse(1_234_567, 2 * MB));

    // Windows reads this with TryGetDouble, macOS as a Double.
    expect(typeof body['actual_size_mb']).toBe('number');
    expect(body['actual_size_mb']).toBe(1.18);
  });

  test('reports max_size_mb as a whole number, which is how the clients read it', async () => {
    // Windows uses JsonElement.TryGetInt64 and returns 0 (no limit known) if
    // the value is fractional, so a non-integer here silently drops the hint.
    for (const maxBytes of [
      MAX_AUDIO_SIZE_BYTES,
      GOOGLE_CHIRP_INLINE_MAX_BYTES,
      GEMINI_INLINE_MAX_BYTES,
      OPENAI_INLINE_MAX_BYTES,
    ]) {
      const body = await bodyOf(fileTooLargeResponse(maxBytes + 1, maxBytes));

      expect(Number.isInteger(body['max_size_mb'])).toBe(true);
    }
  });

  test('never advertises a limit larger than the one actually enforced', async () => {
    // The client turns max_size_mb back into bytes (`mv * 1_048_576`) and uses
    // it to decide what to re-send. If the rounding ever went up, the client
    // would retry a file that is guaranteed to 413 again.
    for (const maxBytes of [
      MAX_AUDIO_SIZE_BYTES,
      GOOGLE_CHIRP_INLINE_MAX_BYTES,
      GEMINI_INLINE_MAX_BYTES,
      OPENAI_INLINE_MAX_BYTES,
    ]) {
      const body = await bodyOf(fileTooLargeResponse(maxBytes + 1, maxBytes));

      expect((body['max_size_mb'] as number) * MB).toBeLessThanOrEqual(maxBytes);
    }
  });
});

// #2704: the provider adapters throw AudioTooLargeError with their own cap, and
// routes/transcribe.ts sends `sizeLimitFields` of it. Every cap an adapter
// throws with, in bytes.
const ADAPTER_CAPS: Record<string, number> = {
  'Azure MAI': AZURE_MAI_MAX_BYTES,
  Gemini: GEMINI_INLINE_MAX_BYTES,
  'Gemini 3.5 Transcribe': GEMINI_TRANSCRIBE_INLINE_MAX_BYTES,
  'Google Chirp': GOOGLE_CHIRP_INLINE_MAX_BYTES,
  'Meta Muse': META_MUSE_MAX_BYTES,
  OpenAI: OPENAI_INLINE_MAX_BYTES,
  Soniox: SONIOX_MAX_BYTES,
};

describe('adapter 413s never advertise more than they enforce (#2704)', () => {
  test('Soniox 14.4 MB cap reads back as 13 MiB, not 14', () => {
    expect(SONIOX_MAX_BYTES).toBe(14_400_000);
    expect(sizeLimitFields(15_000_000, SONIOX_MAX_BYTES).max_size_mb).toBe(13);
  });

  for (const [provider, maxBytes] of Object.entries(ADAPTER_CAPS)) {
    test(`${provider}: max_size_mb × 1_048_576 ≤ ${maxBytes}`, () => {
      const { max_size_mb } = sizeLimitFields(maxBytes + 1, maxBytes);

      expect(Number.isInteger(max_size_mb)).toBe(true);
      // 0 reads as "no limit known" on both clients, so a real cap never says 0.
      expect(max_size_mb).toBeGreaterThan(0);
      expect(max_size_mb * MB).toBeLessThanOrEqual(maxBytes);
    });
  }

  test('a whole-MiB cap is unchanged by rounding down', () => {
    for (const maxBytes of [MAX_AUDIO_SIZE_BYTES, OPENAI_INLINE_MAX_BYTES, AZURE_MAI_MAX_BYTES, META_MUSE_MAX_BYTES]) {
      expect(sizeLimitFields(maxBytes + 1, maxBytes).max_size_mb).toBe(maxBytes / MB);
    }
  });
});

// #2607: the bug hunt's repro, adapted. It asked for `max_size_mb: 9.5`, but
// both native clients parse that field as an integer (see the whole-number
// test above), so the wire field stays a whole number and the fix is the
// message: it states the real 9.5 MB cap and the file in the same unit.
describe('the Google Chirp 413 states the real 9.5 MB cap (#2607)', () => {
  test('Chirp pre-buffer 413 states the real 9.5 MB cap', async () => {
    const response = fileTooLargeResponse(9_600_000, GOOGLE_CHIRP_INLINE_MAX_BYTES);
    const body = await bodyOf(response);

    expect(response.status).toBe(413);
    expect(body['message']).toBe('Audio file must be 9.5 MB or smaller. Your file is 9.60 MB.');
    // The wire fields the clients read are unchanged: a whole-number MiB limit
    // no larger than the enforced one, and the file in MiB.
    expect(body['max_size_mb']).toBe(9);
    expect(body['actual_size_mb']).toBe(9.16);
  });

  test('a whole-MiB cap still reads as before', async () => {
    const body = await bodyOf(fileTooLargeResponse(OPENAI_INLINE_MAX_BYTES + MB, OPENAI_INLINE_MAX_BYTES));

    expect(body['message']).toBe('Audio file must be 25 MB or smaller. Your file is 26.00 MB.');
    expect(body['max_size_mb']).toBe(25);
  });

  test('sizeLimitWords speaks a decimal cap in decimal MB and a MiB cap in MiB', () => {
    expect(sizeLimitWords(9_600_000, 9_500_000)).toEqual({ max: '9.5 MB', actual: '9.60 MB' });
    expect(sizeLimitWords(15_000_000, 14_400_000)).toEqual({ max: '14.4 MB', actual: '15.00 MB' });
    expect(sizeLimitWords(129 * MB, MAX_AUDIO_SIZE_BYTES)).toEqual({ max: '128 MB', actual: '129.00 MB' });
    // A file just over the cap never reads as equal to it.
    expect(sizeLimitWords(9_500_001, 9_500_000).actual).toBe('9.51 MB');
    // Exact sizes stay exact (16.1 * 100 is 1610.0000000000002 in floats).
    expect(sizeLimitWords(16_100_000, 9_500_000).actual).toBe('16.10 MB');
    // A cap is never rounded up past itself.
    expect(sizeLimitWords(10_000_000, 9_999_999)).toEqual({ max: '9.99 MB', actual: '10.00 MB' });
  });
});

describe('request-shape refusals', () => {
  test('a wrong Content-Type is a 400 that echoes what was received', async () => {
    const response = invalidContentTypeResponse('audio/*', 'application/json');

    expect(response.status).toBe(400);

    const body = await bodyOf(response);
    expect(body['error']).toBe('Invalid Content-Type');
    expect(body['received']).toBe('application/json');
    expect(body['message']).toContain('audio/*');
  });

  test('a missing Content-Length is a 400', async () => {
    const response = missingContentLengthResponse();

    expect(response.status).toBe(400);
    expect((await bodyOf(response))['error']).toBe('Missing Content-Length');
  });
});

describe('CORS_HEADERS', () => {
  test('allows the methods the service actually serves, including the preflight', () => {
    expect(CORS_HEADERS['Access-Control-Allow-Methods']).toContain('POST');
    expect(CORS_HEADERS['Access-Control-Allow-Methods']).toContain('OPTIONS');
  });

  test('rides on every refusal, so a browser caller sees the status instead of a CORS error', () => {
    const refusals = [
      licenseRequiredResponse(),
      invalidLicenseResponse(),
      insufficientCreditsResponse(1, 2),
      fileTooLargeResponse(3 * MB, 2 * MB),
      invalidContentTypeResponse('audio/*', 'text/plain'),
      missingContentLengthResponse(),
    ];

    for (const response of refusals) {
      expect(response.headers.get('Access-Control-Allow-Origin')).toBe('*');
    }
  });
});

describe('the public error page', () => {
  test('has an entry for every code the server sends', async () => {
    const page = await Bun.file(new URL('../../../nextjs/src/content/docs/cloud-errors.mdx', import.meta.url)).text();
    const sent = new Set<string>();
    for await (const file of new Bun.Glob('**/*.ts').scan(new URL('..', import.meta.url).pathname)) {
      if (file.endsWith('.test.ts')) continue;
      const source = await Bun.file(new URL(`../${file}`, import.meta.url)).text();
      for (const [, title] of source.matchAll(/errorResponse\(\s*\d{3},\s*'([^']+)'/g)) {
        sent.add(title.toLowerCase().replace(/[^a-z0-9]+/g, '_'));
      }
    }
    expect(sent.size).toBeGreaterThan(20);
    expect([...sent].filter((code) => !page.includes(`\n### ${code}\n`))).toEqual([]);
  });
});

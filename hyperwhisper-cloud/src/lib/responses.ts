// RESPONSE HELPERS
// Standardized JSON responses with CORS headers

import { CREDITS_PER_MINUTE } from './constants';
import { floorToTenth } from './utils';

export const CORS_HEADERS: Record<string, string> = {
  'Access-Control-Allow-Origin': '*',
  'Access-Control-Allow-Methods': 'GET, POST, OPTIONS',
  'Access-Control-Allow-Headers': 'Content-Type',
  'Access-Control-Max-Age': '86400',
};

/** The public page that explains every code (`nextjs/src/content/docs/cloud-errors.mdx`). */
export const ERROR_DOCS_URL = 'https://hyperwhisper.com/docs/cloud-errors';

/** `Invalid license` -> `invalid_license`. */
function codeFor(error: string): string {
  return error.toLowerCase().replace(/[^a-z0-9]+/g, '_').replace(/^_|_$/g, '');
}

/**
 * `error` and `message` are read by installed apps, so their words are fixed.
 * `code` is for programs: a stable name taken from `error`, or the one in
 * `extra` when `error` names something that varies, such as a provider. Any
 * field added to every body here must be a string (`licenseCheckUnavailableResponse`).
 */
export function errorResponse(
  status: number,
  error: string,
  message: string,
  extra?: Record<string, unknown>
): Response {
  const code = typeof extra?.code === 'string' ? extra.code : codeFor(error);
  return new Response(
    JSON.stringify({ error, message, ...extra, code, docs: `${ERROR_DOCS_URL}#${code}` }),
    {
      status,
      headers: { ...CORS_HEADERS, 'content-type': 'application/json' },
    }
  );
}

export function jsonResponse<T>(data: T, headers?: Record<string, string>): Response {
  return new Response(JSON.stringify(data), {
    status: 200,
    headers: { ...CORS_HEADERS, 'content-type': 'application/json', ...headers },
  });
}

// Common error responses
export function licenseRequiredResponse(): Response {
  return errorResponse(401, 'License required', 'HyperWhisper Cloud requires a license key. Add credits to get a key, or use your own API key for free.');
}

export function invalidLicenseResponse(): Response {
  return errorResponse(401, 'Invalid license', 'The provided license key is invalid or expired');
}

/** How long a client waits before it asks again. The apps cap one wait at 10 s. */
const LICENSE_CHECK_RETRY_SECONDS = 10;

/**
 * The key could not be checked: the site was busy, down, slow, or answered with
 * something that is not a verdict (#2059). That says nothing about the key, so
 * it is not a 401. The body holds strings only: the macOS balance reader decodes
 * an error body as string values and drops the message of any other shape.
 */
export function licenseCheckUnavailableResponse(): Response {
  const response = errorResponse(503, 'License check unavailable', 'We could not check your account key right now. Please try again in a moment.');
  response.headers.set('Retry-After', String(LICENSE_CHECK_RETRY_SECONDS));
  return response;
}

export function insufficientCreditsResponse(credits: number, estimated: number): Response {
  const balance = floorToTenth(credits);
  const minutesRemaining = Math.floor(balance / CREDITS_PER_MINUTE);
  const minutesRequired = Math.ceil(estimated / CREDITS_PER_MINUTE);

  return errorResponse(402, 'Insufficient credits',
    `You have ${balance.toFixed(1)} credits remaining. This transcription requires approximately ${estimated.toFixed(1)} credits.`,
    {
      credits_remaining: balance,
      minutes_remaining: minutesRemaining,
      minutes_required: minutesRequired,
      credits_per_minute: CREDITS_PER_MINUTE,
    }
  );
}

export function invalidContentTypeResponse(expected: string, received: string): Response {
  return errorResponse(400, 'Invalid Content-Type', `Content-Type must be ${expected}`, { received });
}

export function missingContentLengthResponse(): Response {
  return errorResponse(400, 'Missing Content-Length', 'Content-Length header is required for streaming transcription');
}

const MIB = 1024 * 1024;

/**
 * The size words of a 413 message, in the unit the cap is written in (#2607).
 * Most caps are whole MiB (`128 * 1024 * 1024`), but Google Chirp's inline cap
 * is 9_500_000 bytes, the "9.5 MB" every client and doc names. Dividing that by
 * MiB and rounding said "9 MB", and called a 9.6 MB file 9.16 MB. A cap that is
 * not a whole number of MiB is spoken in decimal MB, and the file size in the
 * same unit, so the two numbers in one sentence compare.
 *
 * Only the human message uses this. The numeric `max_size_mb` /
 * `actual_size_mb` fields stay in MiB with a whole-number limit: macOS and
 * Windows parse `max_size_mb` as an integer and multiply both by 1_048_576.
 */
export function sizeLimitWords(actualBytes: number, maxBytes: number): { max: string; actual: string } {
  const unit = maxBytes % MIB === 0 ? MIB : 1_000_000;
  return {
    // Cap rounded DOWN and file rounded UP, on whole bytes (`bytes * 100 / unit`
    // is exact for a decimal unit, unlike `bytes / unit * 100`), so a file a
    // few bytes over the cap never reads as equal to it ("must be 9.5 MB or
    // smaller. Your file is 9.50 MB.").
    max: `${Math.floor((maxBytes * 100) / unit) / 100} MB`,
    actual: `${(Math.ceil((actualBytes * 100) / unit) / 100).toFixed(2)} MB`,
  };
}

/**
 * The wire fields the native clients read; see `sizeLimitWords`. The clients
 * turn `max_size_mb` back into bytes (`× 1_048_576`), so it is rounded DOWN:
 * rounding Soniox's 14,400,000-byte cap gave 14, i.e. 14,680,064 bytes, a
 * limit larger than the one enforced (#2704).
 */
export function sizeLimitFields(actualBytes: number, maxBytes: number): { max_size_mb: number; actual_size_mb: number } {
  return {
    max_size_mb: Math.floor(maxBytes / MIB),
    actual_size_mb: parseFloat((actualBytes / MIB).toFixed(2)),
  };
}

export function fileTooLargeResponse(actualBytes: number, maxBytes: number): Response {
  const words = sizeLimitWords(actualBytes, maxBytes);

  return errorResponse(413, 'File too large',
    `Audio file must be ${words.max} or smaller. Your file is ${words.actual}.`,
    sizeLimitFields(actualBytes, maxBytes),
  );
}

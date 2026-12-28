// SHARED CONSTANTS

// Credit system
// Credits per minute used to turn a balance into minutes (`minutes_remaining`,
// `minutes_required`, `credits_per_minute` in /usage and the 402 body) and
// for the size-based estimate in middleware/credits.ts. It is the rate of the
// default Cloud STT route (Grok STT, $0.10/hour = 1.6667 credits/min at 1 credit
// = $0.001), NOT a blended average: a pricier model burns credits faster than
// this. The website's dashboard and admin pages use the same 1.67
// (nextjs/lib/credits-per-minute.ts), so every surface shows the same minutes
// for the same balance (#1657). Actual charges come from cost-calculator.ts.
export const CREDITS_PER_MINUTE = 1.67;

// License cache TTL (seconds)
export const LICENSE_CACHE_TTL_SECONDS = 60 * 60; // 1 hour for valid and invalid keys

// Audio limits
// The global upload cap. The route buffers the whole body (`arrayBuffer()`) on
// a 1 GB Fly machine, so the cap has to fit that machine's memory (#2011).
// 128 MB was already the real ceiling: it is Bun's default body limit, and the
// Bun export in index.ts sets `maxRequestBodySize` to this same constant, so the
// declared cap and the enforced one cannot disagree.
export const MAX_AUDIO_SIZE_BYTES = 128 * 1024 * 1024; // 128 MB
export const BYTES_PER_MINUTE_ESTIMATE = 480_000; // 64kbps encoded audio

// Credit reservation byte rates (#2483). The preflight hold has to cover the
// audio's real length, and a byte count says little about that: an hour of
// 8 kbps Opus is 3.6 MB. So the default route reads the length from the
// container (lib/audio-container-duration.ts) and bounds what it reads with
// these rates. BYTES_PER_MINUTE_ESTIMATE above stays the billing fallback.
//
// Size-only reservations, and audio whose length cannot be read, assume 8 kbps:
// the low end of what voice codecs actually produce, so the hold is not short.
export const RESERVATION_FALLBACK_BYTES_PER_SECOND = 1_000;
// The highest byte rate a legitimate upload could have (48 kHz stereo float32).
// Size divided by this is the shortest any upload can be, so it is the no-hold
// floor checked before the body is read.
export const MAX_UPLOAD_BYTES_PER_SECOND = 384_000;
// The highest byte rate of a lossy codec (512 kbps; MP3 tops out at 320).
// A lossy file's parsed length is never trusted below size divided by this.
export const MAX_COMPRESSED_BYTES_PER_SECOND = 64_000;

// Google Speech V2 sync `recognize` inline cap (also re-exported from
// `providers/google-chirp.ts` for back-compat with existing call sites).
export const GOOGLE_CHIRP_INLINE_MAX_BYTES = 9_500_000;

// Gemini inline-audio cap: total request (incl. base64) must stay under 20 MB
// and base64 inflates ~33%, so raw audio is capped at ~14 MB. Checked against
// Content-Length BEFORE buffering so an oversized upload is rejected early
// rather than after buffering up to MAX_AUDIO_SIZE_BYTES on the Fly machine.
export const GEMINI_INLINE_MAX_BYTES = 14 * 1024 * 1024;

// Gemini 3.5 Transcribe inline-audio cap. The `/v1beta/interactions` endpoint
// has NO file-reference form at all (unlike `:generateContent`, which can point
// at a Files-API upload), so the audio is always inline base64 under the same
// 20 MB request ceiling — raw audio caps at ~14 MB. Deliberately a separate
// constant from GEMINI_INLINE_MAX_BYTES: the two endpoints are different
// products and either ceiling can move without the other.
export const GEMINI_TRANSCRIBE_INLINE_MAX_BYTES = 14 * 1024 * 1024;

// OpenAI hard-rejects audio over 25 MB with a 400. Gate on Content-Length
// BEFORE buffering so an oversized upload is rejected early as a 413 rather
// than after allocating the buffer. Shared with the adapter (defense-in-depth).
export const OPENAI_INLINE_MAX_BYTES = 25 * 1024 * 1024;

// Soniox supports async files up to 300 min, but our request-scoped poll budget
// is POLL_DEADLINE_MS (providers/soniox.ts), and a transcription still "processing" at the deadline
// CANNOT be deleted (Soniox returns 409 transcription_invalid_state) — so
// abandoning it there leaks a running, billable upstream job. Gate overly-long
// uploads BEFORE creating any upstream file/job so we only accept audio we can
// reliably poll to completion and clean up. ~30 min at the 64 kbps byte→seconds
// estimate comfortably covers dictation while keeping a wide margin under the
// deadline at Soniox's faster-than-realtime batch throughput.
export const SONIOX_MAX_BYTES = 30 * BYTES_PER_MINUTE_ESTIMATE;

// Azure MAI-Transcribe accepts payloads up to ~300 MB across its multipart
// upload — beyond that the gateway 413s with a generic "Request entity too
// large" before any model code runs.
export const AZURE_MAI_MAX_BYTES = 300 * 1024 * 1024;

// Meta Muse Voice Transcribe's batch endpoint caps WAV uploads at 32 MB.
export const META_MUSE_MAX_BYTES = 32 * 1024 * 1024;
// The first noncanonical request must reach the adapter so clients can receive
// 415 and retry after normalization. Bound that source at twice the canonical
// cap: 64 MiB is 6.25% of a 1 GiB Fly machine before request/form-data copies,
// while leaving useful headroom for compressed and alternate WAV sources.
export const META_MUSE_SOURCE_MAX_BYTES = META_MUSE_MAX_BYTES * 2;

// AssemblyAI Dictation takes at most 120 s of PCM16 WAV, and neither its docs
// nor our parser limit the sample rate or the channel count. The apps record
// 16 kHz mono (under 4 MB); an imported WAV is sent as it is. This is 120 s at
// 192 kHz stereo (92.2 MB), the top rate of common audio gear, plus room for
// metadata chunks. The vendor's own 256 MB file limit is above our global cap.
// Ref: https://www.assemblyai.com/docs/dictation/audio-requirements
export const ASSEMBLYAI_DICTATION_MAX_BYTES = 96 * 1024 * 1024;

// `/post-process` total-body guard, checked against Content-Length BEFORE
// `c.req.json()` buffers the body, so an unauthenticated oversized request is
// refused before it costs RAM. A real body is small: `text` is capped at
// 100,000 characters, so 2 MB leaves room for JSON escaping and the prompt.
export const MAX_POST_PROCESS_BODY_BYTES = 2 * 1024 * 1024; // 2 MB

// Fly.io's dynamic request routing (`fly-replay`) only honours the replay
// header for requests with bodies ≤ 1 MB. Larger requests are silently
// executed in the original region instead of being replayed. Use 900 KB as
// the gate to leave headroom for any Fly-side accounting.
// Ref: https://fly.io/docs/networking/dynamic-request-routing/
export const FLY_REPLAY_MAX_BODY_BYTES = 900_000;

// API base
export const DEFAULT_API_BASE_URL = 'https://www.hyperwhisper.com';

/** The Next.js license API origin, without a trailing slash. Read per call so tests can set the env. */
export function licenseApiBaseUrl(): string {
  return (process.env.NEXTJS_LICENSE_API_URL || DEFAULT_API_BASE_URL).replace(/\/+$/, '');
}

// Hard timeout for every call to the Next.js license API (validate / credits).
// Without it a hung upstream (Vercel cold start, downstream DB stall, edge
// retry storm) leaves an unresolved `fetch` Promise pinning the request scope,
// which bloats the Bun worker until Fly OOM-kills it. 10s tolerates a cold
// start while still bounding the hang well under client/edge timeouts.
export const LICENSE_API_TIMEOUT_MS = 10_000;

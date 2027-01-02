# HyperWhisper Cloud

This repository contains the source code of the **HyperWhisper Cloud** transcription service — the backend that the macOS, Windows, and iOS HyperWhisper apps talk to when a user opts into cloud transcription or cloud post-processing.

It is fully open source under **Apache-2.0** — the same license as the rest of HyperWhisper — and published here for **auditability**. If you use HyperWhisper Cloud, you can read every line of code that runs between your app and the upstream AI providers we proxy to. The goal is for a technically curious user to be able to verify, in roughly an afternoon, exactly what happens to their audio, their text, and their license key.

## Why use HyperWhisper Cloud

Think of it like **OpenRouter, but for cloud transcription models** — one account that fronts many providers, so you don't integrate and bill each one separately.

Local transcription is free and runs entirely on your machine — you never need Cloud. Cloud exists for people who want a **smoother billing experience**: most of the hosted cloud STT and LLM API models you'd otherwise sign up for one by one — Deepgram, Groq, ElevenLabs, Grok, Azure, Google, and more — are available through a single HyperWhisper Cloud subscription. Instead of juggling a separate API key, dashboard, and invoice for each provider, you get **one license key, one balance of credits, and one centralized invoice**, and you can **swap freely between models** without re-plumbing anything. You pay for the managed, hosted convenience — the source that powers it is all right here.

> If you only want to use the desktop app, you do not need anything in this repo. This is the server-side component.

## What this service does

It is a thin proxy in front of third-party speech-to-text and LLM providers, with three jobs layered on top:

1. **Routing & fallback** — pick a provider per request, retry against alternates if one is unavailable.
2. **License / credit accounting** — verify license keys against the HyperWhisper licensing API, deduct credits after each request, enforce per-IP daily quotas for trial users.
3. **Operational hygiene** — request IDs, timing logs, IP blocks for abusive traffic, prompt-leakage detection in post-processing output.

It does **not** store audio, transcripts, prompts, or LLM output. Requests are processed in memory and the response is returned to the client.

## Endpoints

All endpoints are served from `transcribe-prod-v2.hyperwhisper.com` (production), `transcribe-staging-v2.hyperwhisper.com` (staging), and `transcribe-dev-v2.hyperwhisper.com` (development).

| Method | Path | Purpose | Source |
|---|---|---|---|
| `GET` | `/health` | Fly.io health probe | `src/index.ts` |
| `GET` | `/warmup` | Pre-warm TLS/HTTP2 on hotkey-down (no-op 204) | `src/index.ts` |
| `POST` | `/transcribe` | Audio → text via Deepgram / Groq / ElevenLabs / SpaceXAI Grok | `src/routes/transcribe.ts` |
| `POST` | `/post-process` | Text cleanup via Cerebras / Groq / Anthropic / SpaceXAI | `src/routes/post-process.ts` |
| `GET` | `/usage` | Query credit balance and daily quota | `src/routes/usage.ts` |
| `GET` | `/ws/streaming-deepgram` | WebSocket streaming transcription (Deepgram passthrough) | `src/routes/ws-streaming-deepgram.ts` |

## Architecture

```
HyperWhisper app
      │
      ▼
Fly.io Anycast ──► Nearest of 6 regions (production)
      │
      ├─► Deepgram / Groq / ElevenLabs / SpaceXAI / Meta  (speech-to-text)
      ├─► Cerebras / Groq / Anthropic / SpaceXAI          (post-process LLM)
      │
      ├─► Upstash Redis      (license cache, trial credits, IP quotas, IP blocks)
      └─► hyperwhisper.com   (license validation + credit deduction)
```

The service is stateless. All persistent state lives in Upstash Redis (caching + counters) or in the licensing database behind `hyperwhisper.com/api/license/*`.

## Data handling

This is the part most users come here to check. The relevant code paths are linked.

- **Audio.** Received as a streaming HTTP body, buffered into memory, forwarded to the chosen STT provider over HTTPS. The buffer is discarded when the function returns. Audio is never written to disk and never sent anywhere except the upstream STT provider you selected. See `src/routes/transcribe.ts`.
- **Transcript text.** Returned to the client. For `/post-process`, the input text is forwarded to the chosen LLM provider, the corrected output is returned to the client, and both are discarded. See `src/routes/post-process.ts`.
- **License keys.** Sent over HTTPS as an `Authorization: Bearer` header, or as a query parameter (older apps) or JSON field. Request logs carry `accountKeySource` (`header` / `query`), never the key. The validation result (`{ isValid, credits }`) is cached in Upstash Redis for up to 1 hour, under the key's SHA-256 and, until the change-over is finished (#2012), also under the key itself, to avoid hammering the licensing API on every request. Where a failure log could quote a license key, the key is redacted in full (`<redacted-license-key>`), not masked. See `src/middleware/auth.ts` and `src/lib/log-redaction.ts`.
- **Device IDs (trial mode).** Used as an opaque key into a per-device credit counter in Redis. See `src/lib/redis.ts`.
- **Client IPs.** Used for the per-IP request rate limit and for the IP block list. The rate-limit counters live in Upstash Redis in a 60-second sliding window and expire with it. Per-key counters are keyed on a SHA-256 of the license key, never the key itself. See `src/middleware/rate-limit.ts`.
- **Repeated charges.** The app may send `X-HyperWhisper-Recording-Id`, a random UUID v4 per recording, on `/transcribe` and `/post-process`. After a charge lands, a counter in Upstash Redis records how many times the same work was charged. The key is an HMAC-SHA256 code; the recording ID, the license key and the content are not stored or logged. The value is a number. It expires 7 days after the first charge. It only counts: no charge or response depends on it. See `src/lib/recording-repeat.ts`.
- **Logs.** Provider, GCS, and LLM events are each emitted as one JSON line through `console.log`, `console.warn`, or `console.error` and shipped to Axiom. They contain request IDs, byte counts, timing, provider names, and IPs. They do **not** contain audio, transcripts, prompts, or LLM output.
- An upstream provider's HTTP error is logged as its status, the provider's error code or type, its request ID, and the body's length. The body is never logged because it can quote the request it rejected. See `src/lib/logging.ts` and `src/providers/upstream-error.ts`.

If you find a code path that contradicts the description above, please open an issue.

## Upstream providers

The service is a proxy. Once a request reaches the upstream provider, that provider's own privacy policy and data handling apply.

**Speech-to-text** (`src/providers/`)

- `deepgram.ts` — Deepgram Nova-3 (default). `mip_opt_out=true` is set on every request.
- `groq.ts` — Groq Whisper Large v3.
- `elevenlabs.ts` — ElevenLabs Scribe v2.
- `xai-stt.ts` — SpaceXAI Grok STT.
- `meta.ts` — Meta Muse Voice Transcribe 1.0 through the Meta Model API batch endpoint.

**Post-processing LLMs** (`src/providers/`)

- `openai-compat-chat.ts` — one adapter row each for Cerebras `gpt-oss-120b` (default), Groq `gpt-oss-120b`, SpaceXAI Grok, OpenAI, Gemini and Mistral.
- `anthropic.ts` — Anthropic Claude Haiku 5.5.

Provider selection is per-request via the `X-STT-Provider` / `X-LLM-Provider` header. STT fallback chains are defined in `src/lib/stt-models.ts` (each provider's `fallbackChain`); LLM chains are in `src/providers/llm-provider.ts`.

## Credits and rate limiting

Keep `/post-process` text and prompt to 100,000 characters each. The service reserves at least one credit based on the selected model, the input and the estimated length of the correction. The final charge uses actual usage when available.

All correction attempts share a 180-second deadline. If the deadline expires or the client disconnects before billing starts, the service skips the charge.

- **Licensed users.** Credits are read from the HyperWhisper licensing API and cached in Redis for up to 1 hour. After each request, actual cost is computed from the upstream provider's response (audio duration × per-minute price for STT; token counts × per-token price for LLMs) and deducted via `POST /api/license/credits` on the licensing server.
- **Trial users.** Credits are tracked per device ID in Redis with a fixed allocation (`TRIAL_CREDIT_ALLOCATION` in `src/lib/constants.ts`).
- **Request rate limits.** `/transcribe`, `/post-process`, `/usage` and the `/ws/streaming-*` upgrades allow 120 requests/min per IP (checked before auth) and 60 requests/min per license key (after auth), plus 10 `/ws/streaming-*` upgrades/min per key. Over a limit is a `429` with a `Retry-After` header. If Redis is unreachable the limits fail open (`src/middleware/rate-limit.ts`).
- **Abuse.** IPs added to the Redis block list (`isIPBlocked` in `src/lib/redis.ts`) get a `403` on every endpoint.

Conversion constants — `CREDITS_PER_MINUTE`, `TRIAL_CREDIT_ALLOCATION`, `MAX_AUDIO_SIZE_BYTES`, cache TTLs — are all in `src/lib/constants.ts`.

## Deployment

The service runs on [Fly.io](https://fly.io) under three apps:

| Environment | URL | Fly app | Regions | Deployed by |
|---|---|---|---|---|
| Production | `transcribe-prod-v2.hyperwhisper.com` | `hyperwhisper-transcribe` | 6 regions (iad sjc lhr fra nrt sin) | GitHub Actions |
| Staging | `transcribe-staging-v2.hyperwhisper.com` | `hyperwhisper-transcribe-staging` | 1 region (iad) | GitHub Actions pre-prod gate |
| Development | `transcribe-dev-v2.hyperwhisper.com` | `hyperwhisper-transcribe-dev` | 1 region (nrt) | manual / local |

VM size, region list, and HTTPS settings are in `fly.prod.toml`, `fly.staging.toml`, and `fly.dev.toml`. The container is defined in `Dockerfile` and runs Bun.

## Upload memory

`/transcribe` holds each upload in memory. Fly's concurrency limit counts requests, not bytes, so `src/lib/audio-memory.ts` bounds the bytes: after auth, and before the body is read or a credit is held, an upload waits for room. After 20 s it gets a `503` with `Retry-After: 5`. Clips up to 2 MB, recordings under 16 MB and larger files have separate budgets, so a large file does not hold up dictation. Two 128 MB files run at once on a 1 GB machine.

The logs show `transcribe.audio_memory_waited` for an upload that waited and `transcribe.request_rejected` with `reason: audio_memory_busy` for one that was refused. Change the budgets and the `[[vm]]` memory together; `src/fly-config.test.ts` checks that they fit.

## Tech stack

- **Runtime:** [Bun](https://bun.sh)
- **Framework:** [Hono](https://hono.dev)
- **Language:** TypeScript
- **State:** [Upstash Redis](https://upstash.com)
- **Host:** [Fly.io](https://fly.io)
- **Logs:** Axiom (via Fly log shipper)

## Running locally

```bash
cp .env.example .env   # fill in provider API keys + Upstash + license API URL
bun install
bun run dev            # starts on :8080
bun run typecheck      # tsc --noEmit
```

You will need API keys for the providers you want to exercise and an Upstash Redis instance. Without a real licensing API, only the trial-credit path is meaningful end-to-end.

## Repository layout

```
src/
  index.ts              Hono app entry, route registration
  routes/               One file per HTTP endpoint
  providers/            One file per upstream provider (STT + LLM)
  middleware/           Auth, credits, rate limit
  lib/                  Constants, Redis client, logging, cost calculation,
                        text processing, response helpers
```

## Reporting issues

If you spot something that looks wrong — a privacy concern, a data path that contradicts this README, a security bug — please open an issue on this repo or email r@rayamjad.com.

## License

Apache License 2.0 — see [`LICENSE`](./LICENSE), the same license as the rest of HyperWhisper. The hosted **HyperWhisper Cloud** service (our managed instance, credits, and license keys) is a separate paid offering, even though the backend source that powers it is published here under this license.

### AssemblyAI Dictation

Use existing account authentication with `X-STT-Provider: assemblyai` and `X-STT-Model: dictation` on `POST /transcribe`. Use the existing `ASSEMBLYAI_API_KEY` server secret. Deploy backend support before releasing native clients with this model.

Dictation requires an explicit supported `language`, no `X-STT-Domain`, and valid PCM16 WAV audio up to 120 seconds. Invalid or overlong audio fails without truncation or fallback to ordinary STT. The provider returns cleaned `llm_response`, with raw `text` as a fallback. Default provider cleanup is included even when client post-processing is off; explicitly selected transformations use the existing separate post-processing path.

The all-in rate is $0.62/audio hour (about 10.3333 credits/minute). The WAV header's actual duration drives preflight and final charges. There is no vocabulary or medical surcharge. Vocabulary uses Dictation's `keyterms` field (100 terms / 8000 characters); the existing app sanitizer limits each term to 80 characters. No additional automatic LLM request is made. [Provider contract](https://www.assemblyai.com/docs/dictation).

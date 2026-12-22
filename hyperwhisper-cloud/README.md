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
- **License keys.** Sent over HTTPS as a query parameter or form field. The validation result (`{ isValid, credits }`) is cached in Upstash Redis for up to 1 hour to avoid hammering the licensing API on every request. Where a failure log could quote a license key, the key is redacted in full (`<redacted-license-key>`), not masked. See `src/middleware/auth.ts` and `src/lib/log-redaction.ts`.
- **Device IDs (trial mode).** Used as an opaque key into a per-device credit counter in Redis. See `src/lib/redis.ts`.
- **Client IPs.** Used for the per-IP request rate limit and for the IP block list. The rate-limit counters live in Upstash Redis in a 60-second sliding window and expire with it. Per-key counters are keyed on a SHA-256 of the license key, never the key itself. See `src/middleware/rate-limit.ts`.
- **Logs.** Structured JSON, emitted via `console.log` / `console.warn` and shipped to Axiom. They contain request IDs, byte counts, timing, provider names, and IPs — they do **not** contain audio, transcripts, prompts, or LLM output. An upstream provider's HTTP error is logged as its status, the provider's error code or type, its request ID and the body's length, never the error body, which can quote the request it rejected. See `src/lib/logging.ts` and `src/providers/upstream-error.ts`.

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

### Machine memory

Production and staging machines have 512 MB. An idle process uses about 62 MB. The rest is for uploads, which are buffered whole.

Fly's concurrency limit counts requests, not bytes, so `src/lib/audio-memory.ts` bounds the memory uploads can hold. An upload waits for room before its body is read and before any credit is held. After 20 s it gets a `503` with `Retry-After`. Short clips, ordinary recordings and large files (16 MB and up) have separate budgets, so a large file does not block dictation.

**The cost: a machine handles one very large file at a time.** Two files near 128 MB do not fit together. A real provider usually needs more than 20 s for such a file, so a second one that reaches the same machine meanwhile will usually get the `503`, and a retry a few seconds later can get it again. While it waits it also holds one of the machine's 25 request slots.

Change the budgets and the `[[vm]]` memory together. `src/fly-config.test.ts` checks that they fit.

Measured with fake providers that answer after 800 ms, at a hard 512 MB limit:

| Load | Before the upload budgets | With them |
|---|---|---|
| 25 concurrent 30 s clips | 181 MB | 137 MB |
| 25 concurrent 5 min clips | out of memory | 289 MB |
| One 128 MB multipart upload at a time | out of memory | 327 MB |
| 25 concurrent 128 MB uploads | out of memory (at 1 GB too) | 365 MB, most get a `503` |
| Clips, 128 MB uploads and `/post-process` mixed | out of memory | 417 MB |
| The same mix beside 12 live streaming sessions | not measured | 403 MB |
| 128 MB uploads beside 22 `/post-process` calls near their 2 MB cap | out of memory | 482 MB |

The budgets do not cover two things. A live streaming session can buffer up to about 2 MB, so 25 of them hold at most 50 MB. A `/post-process` body is normally a few KB but may be 2 MB, which is the last row.

The real margin is smaller than the table suggests, because a 512 MB machine's own kernel uses part of the 512 MB. With 450 MB instead, every row passed except the last, which was killed in 2 of 3 runs. `swap_size_mb = 512` in the Fly config is there for that case: with 512 MB of swap allowed, the same load at 450 MB passed 3 of 3 runs and used at most 61 MB of swap. Swap on a real machine is on disk and was not measured, so during the 48 hours also watch swap use and the `/health` check in the machine's Fly metrics.

**Before merging, try staging.** The numbers above come from a memory-limited process, not from a Fly machine. Run the `cloud-deploy-staging` workflow on the branch, then:

1. Run `fly ssh console --app hyperwhisper-transcribe-staging -C "cat /proc/meminfo"`. `MemTotal` should be at least 450 MB and `SwapTotal` about 512 MB. Stop if either is lower.
2. Send one real file over 16 MB through each multipart provider (Azure MAI, ElevenLabs, Groq, Meta, Mistral, OpenAI, xAI), where its size limit allows. Those bodies are built by `src/providers/audio-form.ts`, and only fake providers have received them so far.

**Deploy.** Merge to `main`. `cloud-deploy-prod.yml` deploys staging, runs the smoke test, and only then deploys production. Check the size with `fly scale show --app hyperwhisper-transcribe`.

**Watch for 48 hours.** In Axiom, on the dataset that receives the Fly logs:

```kusto
// Memory per machine. Compare rssMb with the week before. Look closer if memAvailableMb drops under 60.
['hyperwhisper-fly']
| where ['fly.app.name'] == "hyperwhisper-transcribe" and message contains "transcribe.request_done"
| extend j = parse_json(message)
| summarize p50 = percentile(toreal(j.rssMb), 50), p99 = percentile(toreal(j.rssMb), 99), max(toreal(j.rssMb)), min(toreal(j.memAvailableMb)) by tostring(j.flyMachineId), bin(_time, 1h)

// Out-of-memory kills and boots. Expect none outside a deploy.
['hyperwhisper-fly']
| where ['fly.app.name'] == "hyperwhisper-transcribe"
| where message contains "Out of memory" or message contains "oom-kill" or message contains "machine.boot"
| summarize count() by bin(_time, 1h), message

// Uploads that waited for room, or were refused. A refusal with clientAborted true had no one left to see it.
['hyperwhisper-fly']
| where ['fly.app.name'] == "hyperwhisper-transcribe"
| where message contains "transcribe.audio_memory_waited" or message contains "audio_memory_busy"
| extend j = parse_json(message)
| where tostring(j.clientAborted) != "true"
| summarize count() by tostring(j.reason), bin(_time, 1h)
```

**Roll back** on any out-of-memory kill, any boot outside a deploy, or more than a few `audio_memory_busy` refusals a day:

1. In `fly.prod.toml` and `fly.staging.toml`, set `memory = '1gb'` and `memory_mb = 1024`. Set the same values in `src/fly-config.test.ts`.
2. Merge to `main`. The same workflow redeploys staging, then production.
3. If the refusals are the problem, revert the whole pull request instead. That removes the upload budgets too.

There is no data to migrate. For an immediate fix, `fly scale memory 1024 --app hyperwhisper-transcribe` restarts the production machines with 1 GB (use `--app hyperwhisper-transcribe-staging` for staging). Still do step 1, or the next deploy sets 512 MB again. The swap setting can stay.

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

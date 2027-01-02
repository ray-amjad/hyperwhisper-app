# CLAUDE.md

HyperWhisper Cloud — Bun + Hono transcription service on Fly.io. Routes audio across Deepgram / Groq / ElevenLabs / Grok / Azure MAI / Google Chirp with credit accounting via Upstash Redis and the Next.js license API.

## Project map

- `src/routes/transcribe.ts` — main `/transcribe` route, header gates, walks the chain the registry gives it
- `src/routes/ws-streaming-shared.ts` — vendor-neutral live-transcription shell (upgrade preflight, client protocol, audio caps, backpressure, credit cutoff, billing); `ws-streaming-deepgram.ts` and `ws-streaming-gemini-transcribe.ts` are just vendor adapters over it
- `src/lib/stt-models.ts` — STT registry: routable (provider, model) pairs, preflight rates, each provider's `fallbackChain` (`selfOnly` is derived from it), and its public label (`servedName` → `servedNameFor()` / `formatProviderName()`)
- `src/lib/llm-models.ts` — LLM registry for `/post-process`: one row per (provider, model) with wire id, served label, default flag, rates and output cap; the allowlist, served names, defaults and LLM cost (`computeLLMChatCost` / `computeAnthropicCost`) all read it. Rows must match `shared-app-classification/cloud-pp-catalog.json` (parity tests in `llm-dispatch.test.ts` and `cost-calculator.test.ts`)
- `src/providers/` — per-upstream clients (`deepgram.ts`, `groq.ts`, `elevenlabs.ts`, `xai-stt.ts`, `azure-mai.ts`, `google-chirp.ts`, `gemini.ts`, `gemini-transcribe.ts`) plus shared `types.ts`, `utils.ts`, `audio-limits.ts` (the per-provider size caps and the pre-buffer gate), `gcs-storage.ts` (Chirp's GCS staging), `vendor-api-keys.ts` (each vendor's API-key env names), `model-variants.ts` (models on their own endpoint, e.g. AssemblyAI Dictation), `geo-availability.ts` (the blocked-region plan), `reservation.ts` (the preflight USD/min behind `maxReservationUsdPerMinute()`), `dispatch.ts` (the id → adapter map behind `transcribeWithProvider()`), `language-codes.ts` (per-provider language-code normalization), `wav-header.ts` (the PCM16 WAV header parser) and `llm-provider.ts` (the `/post-process` LLM chain, failover and retry over the LLM adapters)
- `src/lib/` — `constants.ts` (size caps + replay limit), `audio-memory.ts` (how many upload bytes one machine takes at once; its budgets and the `[[vm]]` memory change together), `google-auth.ts`, `cost-calculator.ts`, `redis.ts`, `responses.ts`, `logging.ts`, `errors.ts` (`ProviderUnavailableKind`, the failure vocabulary `providers/` and `latency-report.ts` share). Nothing in `lib/` imports `providers/`
- `src/middleware/` — `auth.ts`, `credits.ts`, `credit-holds.ts`, `request-gate.ts` (IP block → auth → key rate limit, the one order every key-accepting route runs), `key-admission.ts` (that auth read, key count and the first credit hold in one Redis round trip), `rate-limit.ts` (Upstash sliding-window request limits — see below)
- `references/custom-vocab.md` — Deepgram vocabulary boosting rules

## Deployment environments

| Environment | URL | Fly app | Deployed by |
|-------------|-----|---------|-------------|
| Development | `transcribe-dev-v2.hyperwhisper.com` | `hyperwhisper-transcribe-dev` | manual / local (`fly.dev.toml`) |
| Staging     | `transcribe-staging-v2.hyperwhisper.com` | `hyperwhisper-transcribe-staging` | GitHub Actions pre-prod gate (`fly.staging.toml`) |
| Production  | `transcribe-prod-v2.hyperwhisper.com` | `hyperwhisper-transcribe` | GitHub Actions (`fly.prod.toml`) |

<important if="you need to build, typecheck, or deploy the backend">

| Command | What it does |
|---|---|
| `bun --bun ./node_modules/.bin/tsc --noEmit` | TypeScript typecheck |
| `fly deploy --config fly.dev.toml` | Deploy to dev (`hyperwhisper-transcribe-dev`) — manual/local |
| `fly deploy --config fly.staging.toml` | Deploy to staging (`hyperwhisper-transcribe-staging`) — normally CI-only |
| `fly deploy --config fly.prod.toml` | Deploy to prod (`hyperwhisper-transcribe`) |
| `fly logs --app hyperwhisper-transcribe-dev` | Tail dev logs |
| `fly logs --app hyperwhisper-transcribe-staging` | Tail staging logs |
| `fly logs --app hyperwhisper-transcribe` | Tail prod logs |

Iterate locally against dev; CI deploys staging as the pre-prod gate and smoke-tests it before promoting to prod.
</important>

<important if="you are adding, upgrading, or pinning a dependency here, or CI fails with `lockfile had changes, but lockfile is frozen`">

**Bun is the only package manager in this folder, and `bun.lock` is the only lockfile.** The Dockerfile, `tools/check.sh`, `cloud-deploy.yml` and both deploy workflows all run `bun install --frozen-lockfile` against it.

- After any change to `package.json`, run `bun install` and commit the updated `bun.lock` in the same commit.
- Never add `pnpm-lock.yaml`, `package-lock.json`, or a `packageManager` field. A second lockfile is what broke this before: a Dependabot bump updated `pnpm-lock.yaml` and `package.json` but not `bun.lock`, the pnpm-based typecheck job stayed green, and every production deploy failed at the bun install for 9 days — silently, because nothing runs on the PR.
- Never "fix" a red lockfile check by dropping `--frozen-lockfile`. Regenerate the lockfile instead.
</important>

<important if="you are about to set, change, rotate, or deploy Fly secrets / env vars on the staging or production apps, or a deploy is failing with `<VAR> not configured`">

Don't touch them with `fly secrets set` / `fly secrets deploy`. The Fly secrets on `hyperwhisper-transcribe-staging` and `hyperwhisper-transcribe` (provider API keys, Upstash, Google SA, license API URL, etc.) are **synced automatically from Infisical** — a manual change drifts from the source of truth and gets overwritten on the next sync. To add or rotate a secret, change it in Infisical and re-sync; that stages and deploys it to the Fly apps. If a deploy 500s with `<VAR> not configured`, the secrets are staged-but-not-deployed or out of sync — re-sync from Infisical rather than running `fly secrets deploy` by hand.
</important>

<important if="you are touching Deepgram vocabulary, the `initial_prompt` query param, or `buildInitialTranscriptionPrompt` in any client">

Read `references/custom-vocab.md`. Nova-3 only supports `keyterm` in monolingual mode; auto-detect mode silently drops `keywords` / `keyterm`. Client-side cap: 100 terms.
</important>

<important if="you are modifying the transcribe route, the request flow, or which clients hit the Fly host">

Client entry points that terminate at `/transcribe`:
- macOS: `app/macos/hyperwhisper/Managers/Transcription/Providers/Cloud/HyperWhisperCloudProvider.swift` (`buildInitialTranscriptionPrompt`) and `HyperWhisperRoutedTranscription.swift` (for Azure MAI / Google Chirp)
- Windows: `app/windows/HyperWhisper/Services/HyperWhisperCloudService.cs` and `HyperWhisperRoutedTranscriptionClient.cs`

Changes to query params (`account_key` / legacy `license_key`, `device_id`, `language`, `initial_prompt`, `mode`), `X-STT-Provider`, response shape, or error codes must land in clients in the same PR cycle.

`mode` and `language` ride along to the charge, so `src/lib/request-labels.ts` bounds them before any hold or vendor call: `mode` must be absent or a mode id (UUID), `language` absent or any value of at most 35 UTF-8 bytes with no control characters — free text like `en US` is accepted and falls back to auto-detect downstream (`/transcribe` 400s either; the live preflight 400s `language`). A client that starts sending a new `mode` shape or a longer `language` needs that file changed first. The charge body itself is built by `src/lib/charge-body.ts`, which keeps it under 4 KB whatever the metadata holds (the licence API refuses a body over 16 KB, and a refused charge is a free transcription).

Every native request also carries `X-HyperWhisper-Platform` (`macos` / `windows`) and `X-HyperWhisper-Version` (app version). `src/lib/client-info.ts` reads them onto `transcribe.request_start`, `transcribe.request_done`, and `post_process.request_start` as `clientPlatform` / `clientVersion`, falling back to the `User-Agent` for builds shipped before the headers existed. They are caller-supplied labels for logs only — never gate auth, billing, or routing on them. Client side: `HyperWhisperClientInfo.swift` (macOS) and `ClientInfoHeaders.cs` (Windows).

The auth credential is accepted under **two param names**: `account_key` (canonical, preferred) and `license_key` (legacy alias). Every entry point (`transcribe`, `post-process`, `usage`, and every `/ws/streaming-*` route via `makeStreamingPreflight`) reads `account_key` first, then falls back to `license_key` (one reader: `readAccountKey` in `src/lib/account-key.ts`), so installed native apps that still send `license_key` keep working. Both carry the same key string — they're aliases, not different credentials.

The site takes a key typed in lower case (#2938): it looks the key up as sent, then in upper case, and marks the second kind of match with `matched_upper_case: true` in the validate reply. `validateAuth` then goes on with the upper-case key, so the licence cache, the credit holds and the charge all use the stored spelling. Never answer a typed key from the upper-case key's cache entry: an old imported key can hold lower-case letters, and its upper-case twin can be another account. So a key typed in lower case costs a site lookup (and a `license_lookup` slot) on every request. Key anything on `auth.licenseKey`, never on the key as the request carried it.

`/transcribe`, `/usage` and every `/ws/streaming-*` upgrade also take the key as `Authorization: Bearer <key>` (`readRequestAccountKey`, #2012), and the header wins over the query. New client code sends the header: a URL ends up in access logs. The query stays for installed apps; `accountKeySource` (`header` / `query` / `none`) on `transcribe.request_start`, `usage.request_ok` / `usage.request_rejected` and `ws_streaming.auth_done` / `ws_streaming.auth_rejected` shows who still uses it.
</important>

<important if="you are touching rate limits, `src/middleware/rate-limit.ts`, or adding a key-accepting route">

`src/middleware/rate-limit.ts` holds every request limit: Upstash sliding windows (`@upstash/ratelimit`) on the cloud's own Upstash database, one 60 s window per bucket (#2010).

| Bucket | Limit | Keyed on | Where it runs |
|---|---|---|---|
| `ip` | 120 / min | `getClientIP` (the helper `isIPBlocked` uses) | `ipRateLimit` route middleware in `src/index.ts`, BEFORE the route parses a body or checks the key |
| `key` | 60 / min | SHA-256 of the account key (never the raw key) | the request gate (`src/middleware/request-gate.ts`): `openRequestGate` runs the IP block, its `admitKey` runs `validateAuth` then `keyRateLimitResponse`, before any credit hold. `/usage` passes `auth: 'route'` (rate limit BEFORE its own lookup) |
| `ws_upgrade` | 10 / min | same key hash | `makeStreamingPreflight`, on top of `key` — an upgrade counts against both |
| `license_lookup` | 20 / min | `getClientIP`, an IPv6 address as its /64 | `validateAuth`, just before it asks the site: a licence-cache miss or a forced refresh. A cached key never counts |

Limited: `/transcribe`, `/post-process`, `/usage` and every `/ws/streaming-*` upgrade. `/health` and CORS preflights are not. `/warmup` always answers 204; with a bearer key, its background check counts the `ip` bucket first, then uses `openRequestGate` for the block and auth checks. A cache miss also counts `license_lookup`; warmup never counts `key`. `POST /internal/license-cache/invalidate` (site → cloud after an Account Key rotation, gated by `x-internal-secret` = `HYPERWHISPER_INTERNAL_SECRET`, `src/routes/internal-license-cache.ts`) runs `ipRateLimit` only; it accepts no key as a credential. A new foreground key-accepting route needs `ipRateLimit` in `index.ts` and `openRequestGate` + `admitKey` (never its own `isIPBlocked` / `validateAuth` / `keyRateLimitResponse` sequence); a new `/ws/streaming-*` route gets the key buckets from `makeStreamingPreflight` but still needs `ipRateLimit` in `index.ts`.

Over a limit: HTTP 429, a `Retry-After` header in whole seconds, and the usual `{ error: 'Too many requests', message, retry_after_seconds }` body; the log line is `rate_limit.rejected` (endpoint + bucket, never the IP or key). The native clients already treat 429 as rate limited.

**The checks share Redis round trips; the rules above do not change.** `src/lib/admission-scripts.ts` holds two Lua scripts: the `ip` bucket plus the IP block entry (run by `ipRateLimit`, which hands the entry to the gate), and the cached licence plus the `key` bucket plus the route's first credit hold (run by `admitKey` through `src/middleware/key-admission.ts`). With a cached licence that is 3 trips before the provider on `/transcribe` (the exact hold is the third) and 2 on `/post-process`. A step the script leaves out, and every step when the script fails, is done by the separate call. The window arithmetic and key names are `@upstash/ratelimit`'s, because `/usage` and the live upgrades still count the same buckets through the library: change one and `admission-scripts.test.ts` fails. A route that takes a hold right after the gate passes it to `admitKey(key, firstHold)`, priced exactly as its `validateCredits` call.

**Fails open.** No Upstash env, an Upstash error, or a check slower than `RATE_LIMIT_TIMEOUT_MS` (1 s; @upstash/ratelimit then answers `{ success: true, reason: 'timeout' }`) serves the request and logs `rate_limit.unavailable` with `failOpen: true` — same stance as `isIPBlocked`. When Redis answers but refuses the combined IP script, the library's own check runs instead, logged as `ip_admission.unavailable`. Tests swap the store with `setRateLimitStoreForTests`.

The site limits the routes this service calls, per caller IP: `GET /api/license/credits` (the `/usage?force_refresh=true` read) 300/min and `/api/license/validate` 30/min, on separate budgets. `validateAuth` sends `x-internal-secret`, and the site counts a validate call that carries the right one on a separate allowance, 1200/min per exit address; without it (unset on either side) the call is answered on the public 30/min. Every machine in a Fly region shares one exit address, so a 429 from either means the whole region hit it. Only a readable yes (2xx) or a readable no (2xx or 400) from validate is a verdict on the key. Anything else (429, 5xx, a timeout, a network error, another status, a reply it cannot read) is never cached, and every route answers 503 `license_check_unavailable` with `Retry-After`, not 401 (#2059). `POST /api/license/credits` (the deduction) is not limited.
</important>

<important if="you are touching google-chirp.ts, gcs-storage.ts, or the GCS scratch bucket">

Speech V2 sync `recognize` enforces TWO caps: ≤ 10 MB AND ≤ ~60 s. Both rejections are 400 INVALID_ARGUMENT. `google-chirp.ts` gates inline on both — the duration gate uses `estimateAudioSeconds(byteLength, contentType)` with a 55 s budget. Logs `provider.inline_disqualified_by_duration` when a payload fits bytes but fails duration.

Delivery paths:
- ≤ 9.5 MB AND ≤ ~55 s estimated → inline base64 → sync `recognize` (~5–15 s)
- otherwise → GCS upload → `batchRecognize` LRO + polling (~15–300 s)

Every Chirp network call carries an explicit timeout budget — none of them use the shared 15 s `DEFAULT_PROVIDER_TIMEOUT_MS` from `providers/utils.ts`, because 15 s sits at the top of the inline path's own normal range: `SYNC_RECOGNIZE_TIMEOUT_MS` 45 s (inline), `BATCH_POLL_FETCH_TIMEOUT_MS` 8 s per poll under a 300 s `BATCH_POLL_DEADLINE_MS`, GCS upload `max(30 s, 1 s/100 KB)`. Chirp is `selfOnly`, so a timeout is a hard 502 with no fallback provider to absorb it. Budget generously; don't "simplify" one of these back to the default.

batchRecognize submits intentionally OMIT `processingStrategy`. The unset default is Google's IMMEDIATE path; the named `DYNAMIC_BATCHING` enum is the opposite — a deferred 24-hour queue. Don't re-add the field.

`batchRecognize` result shape gotcha: `totalBilledDuration` lives on `fileResult.metadata`, NOT `fileResult.transcript.metadata`. `normalizeSpeechResults` merges all three candidate metadata levels (transcript, file, operation) — preserve the merge when refactoring.

`delivery` log field: post-deploy values are `inline` or `gcs+batch` (was `gcs` historically). Axiom queries on `delivery == 'gcs'` need updating to `delivery in ['gcs', 'gcs+batch']`.

On unwind (throw or poll deadline) the provider issues a best-effort `operations.cancel` so Google stops billing — `provider.operation_cancelled` event. Residual orphan risk: if the *submit* RPC times out before reading `submitData.name`, we never learned the operation name; the GCS delete still runs and Google 404s on the scratch.

GCS upload timeout: `max(30 s, 1 s per 100 KB)`. Transient GCS failures (timeout, network error, 429, 5xx) route through `ProviderUnavailableError('GCS upload', ...)` so transcribe.ts surfaces 502 via the chain-fail path. Non-transient (403 bad IAM, 404 missing bucket) stay as plain `Error` to fail fast.

Pre-buffer size gate: `/transcribe` 413s before allocating an ArrayBuffer when `X-STT-Provider: google-chirp` + no bucket + Content-Length > 9.5 MB. The cap and the bucket condition live in `src/providers/audio-limits.ts` (`preBufferMaxBytes`), not in the route — add a row there for a new provider with a payload cap.
</important>

<important if="you are touching gemini-transcribe.ts, gemini.ts, or anything that routes audio to a Gemini model">

There are **two** Gemini STT paths here and they are not interchangeable:

| Provider id | Adapter | Endpoint | Models |
|---|---|---|---|
| `gemini` | `providers/gemini.ts` | `models/{model}:generateContent` | the multimodal LLMs (`gemini-3.8-flash`, …) |
| `gemini-transcribe` | `providers/gemini-transcribe.ts` | `/v1beta/interactions` | `gemini-3.5-transcribe` |
| `gemini-transcribe` (live) | `routes/ws-streaming-gemini-transcribe.ts` | `BidiGenerateContent` WebSocket | `gemini-3.5-transcribe-live` |

Both read the same `GEMINI_API_KEY` (no new secret), and both inherit Google's
paid-tier no-training posture — there is no per-request opt-out flag on either.

**TRAP 1 — never route a `gemini-3.5-transcribe*` model through `:generateContent`.**
That endpoint *accepts* the id, *bills the audio*, and returns a content part with
empty text and no error: a silent, paid no-op. Verified against the live API. Only
`/v1beta/interactions` serves these models. Same rule on the native side, in
`shared-core-rs/crates/hw-net/src/providers/gemini_transcribe/mod.rs`.

**TRAP 2 — `custom_vocabulary` is mutually exclusive with `diarization_mode` AND
with `timestamp_granularities`**, each an HTTP 400 (`custom_vocabulary is
incompatible with diarization.` / `... with timestamps.`). Vocabulary wins for a
dictation app. `buildTranscriptionConfig()` is the single place that resolves it;
today nothing asks for the extras, because `/transcribe` returns text only. A
future word-timings change must go through that function, not add the field next
to the vocabulary.

Billing quirks, both load-bearing:
- Audio bills at **25 tokens/sec**, not the 32 tok/s of the `:generateContent`
  models. `GEMINI_AUDIO_TOKENS_PER_MINUTE` / the gemini rows' token rates /
  `computeGeminiTranscriptionCost` are for the LLM path — never reuse them here.
- `usage.total_output_tokens` is **always 0** on this endpoint, so the output half
  of the bill is *estimated* from the transcript length (~4 chars/token) in
  `estimateGeminiTranscribeOutputTokens`. That is a decision, not an oversight; if
  Google ever populates the field, prefer it and delete the estimate.

**TRAP 3 — the live model is WebSocket-only, and its config sits somewhere else.**
`gemini-3.5-transcribe-live` is not served by `/v1beta/interactions` at all (404
"Model not found"; the HTTP adapter rejects it up front). On the live socket the
transcription config goes at **`setup.input_audio_transcription`** — sending the
pre-recorded position (`setup.generation_config.transcription_config`) closes the
socket with **1007**. Verified live. `shared-conformance/live-frame-vectors.json`
pins every client→server frame and is read directly by
`ws-streaming-gemini-transcribe.test.ts`, by the Rust core's
`live_frame_vectors.rs`, and by the native streaming strategies — change the shape
there, not in one consumer.

Live partial/final semantics, verified live over a two-utterance session:
`serverContent.interimInputTranscription` repeats and is cumulative **within the
current turn**, then restarts after that turn's final;
`serverContent.inputTranscription` is that turn's committed text only. So they map
straight onto the client protocol's `is_final:false` (replacement preview) and
`is_final:true` (append-me delta) — **do not prefix-diff them**. (Grok's live
frames are cumulative across the whole session and DO need diffing; the two look
alike and are not.) Google never closes the socket after `audio_stream_end`, so
the route sends it on `stop` and closes itself after a 5 s grace.

Route naming: `/ws/streaming-{sttProvider}`, so this one is
`/ws/streaming-gemini-transcribe` — **not** `/ws/streaming-gemini`, which would
name the other provider. Clients derive the path from the catalog entry.

Other verified behaviour: an invalid API key comes back as **400**
`API key not valid` (never 401) — the adapter folds that into an auth failure.
`language_codes` accepts a bare subtag (`en`) as well as `en-US`, unlike Chirp.
The 45 s timeout is deliberate: warm calls are 2.5–4.5 s regardless of clip
length, but a cold path took 35 s and this provider is self-only.
The inline base64 cap (14 MB raw) has **no** overflow path — the endpoint has no
file-reference form at all — so oversize is a hard 413.
</important>

<important if="you are spinning up a new Fly app or env that needs the GCS scratch bucket">

1. Create a private GCS bucket in the same region as `GOOGLE_SPEECH_REGION` (default `global`). Suggested name: `hyperwhisper-stt-scratch`.
2. Grant the Speech service account on the bucket:
   - `roles/storage.objectAdmin` (write + delete)
   - `roles/speech.editor` is already on the SA at project level
3. Add a lifecycle rule: delete objects in prefix `stt-temp/` older than 1 day (durable backstop for any object that escapes the `finally` delete).
4. Set the Fly secret:
   ```bash
   fly secrets set GOOGLE_SPEECH_GCS_BUCKET=hyperwhisper-stt-scratch \
     --app hyperwhisper-transcribe-dev
   fly secrets set GOOGLE_SPEECH_GCS_BUCKET=hyperwhisper-stt-scratch \
     --app hyperwhisper-transcribe
   ```

Without the secret, Chirp falls back to inline-only and 413s any audio > 9.5 MB. No other code changes are required to enable the GCS+batch path.
</important>

<important if="you are touching azure-mai.ts or anything that routes audio to Azure MAI-Transcribe">

`azure-mai` serves **two models**, chosen by `X-STT-Model`: `mai-transcribe-2` (the registry default, $0.10/hr — a Microsoft limited-time offer) and `mai-transcribe-1.5` ($0.006/min). A client that sends no `X-STT-Model` is migrated onto v2 — that is what `defaultModel` in `stt-models.ts` means, and `azure-mai.ts` READS that field rather than restating it, so the two cannot disagree.

The two differ on the wire and the difference is not cosmetic:
- Wire model string: `mai-transcribe-1.5` stays lowercase (that is what shipped and works); v2 is `MAI-Transcribe-2`, the doc's capitalisation. An explicit two-entry map, never a case transform.
- v2 only sends `enhancedMode.modelOptions.transcribeStyle: "clean"`. v2's upstream default flipped to `verbatim`, so omitting it would start returning "um"/"uh" to dictation users. Do NOT add `diarization` (a top-level sibling) or `modelOptions.timestamps` — both change the response shape, and the parser reads `combinedPhrases[0].text`.
- Locales differ: 60 for v2, 42 for 1.5 (`AZURE_MAI_MODEL_LOCALES` in `providers/language-codes.ts`), and the rates differ (each model's `billing` row in `lib/stt-models.ts`, which both the reservation and the charge read). Locales are keyed on the resolved model, so a model added to the registry needs a locale row too.

Both models accept only **WAV, MP3, FLAC**. Anything else (m4a, mp4, webm, opus, ogg, aac, wma) throws `UnsupportedAudioFormatError` BEFORE the multipart upload is built and surfaces as HTTP **415**. Logs `provider.unsupported_audio_format`. Client implication: macOS/Windows must pre-convert non-accepted formats before sending — usually to WAV.

Upload cap: 300 MB. Larger payloads throw `AudioTooLargeError('Azure MAI', ...)` at entry → HTTP 413.

`azure-mai` is a **self-only fallback chain** — no silent substitution to Deepgram/Groq. A 5xx surfaces as 502 with a fixed "<provider> is currently unavailable" message; the upstream error goes only to the `transcribe.request_fail` log (#2131).

Ref: https://learn.microsoft.com/en-us/azure/ai-services/speech-service/mai-transcribe
</important>

<important if="you are touching the ElevenLabs provider, the fly-replay logic, or a provider's `fallbackChain`">

ElevenLabs is geo-blocked from `nrt` (JP), `bom` (IN), `maa` (IN) — the block surfaces as a 200 OK with a text/html FAQ page, NOT a JSON error. The blocked-region list, the `iad` replay region and the replay body cap all live in `src/providers/geo-availability.ts`, not in the route. Add a geo-blocked provider as a row in its `GEO_BLOCKS` table. `transcribe.ts` only carries out the plan: it asks `planGeoRouting(provider, contentLength)` and sets the `fly-replay` header the plan names.

Fly only honours replay for bodies ≤ 1 MB (we gate at 900 KB / `FLY_REPLAY_MAX_BODY_BYTES` for safety). Oversized uploads from a blocked region get `action: 'drop_from_chain'`, and the route then:
- logs `transcribe.fly_replay_skipped_oversized`
- narrows the fallback chain with `reachableFromRegion()` — never by naming a provider id in a filter
- executes the next provider (Deepgram → Groq) in-region

`google-chirp` and `azure-mai` are self-only chains; editing a `fallbackChain` in `src/lib/stt-models.ts` can break the "no silent substitution" contract. That field is the only place a chain is authored — the route asks for it via `fallbackChainFor()` and asks `isSelfOnly()` whether a provider has siblings. Never re-derive either in a caller.

To add an STT provider: register it in `src/lib/stt-models.ts` (add `servedName` only if its public label differs from its id), then add its adapter row to `src/providers/dispatch.ts`. The route dispatches by id through `transcribeWithProvider()` and labels by `servedNameFor()`, so it needs no edit. The deploy smoke test reads the same label function — do not write a second label rule anywhere.

Add a row to `PREMIUM_ROUTES` in `src/providers/reservation.ts` as well **if** the provider can route a request to a tier that costs more than any of its `models[]` rows — an adapter-chosen fast path, not a model the caller can select. AssemblyAI's sync path is the one today. A missing row under-reserves credits, and an under-reservation lets the request deduct more than was held for it. Everything else prices itself from the registry, so most providers need no row.
</important>

<important if="you are touching a provider's data retention / logging / training opt-out behaviour, or adding a new provider">

The **public source of truth** for our retention/training posture is the docs site page `nextjs/src/content/docs/data-privacy.mdx` (in the app repo, ships at hyperwhisper.com/docs/data-privacy) — keep it accurate when this behaviour shifts.

Controls applied in this backend: Deepgram `mip_opt_out=true` per request (also in `ws-streaming-deepgram.ts`); AssemblyAI `DELETE /v2/transcript/{id}` after fetch (`bestEffortDeleteTranscript`); Soniox async-artifact delete; Groq account-level ZDR; Gemini paid-tier (no training), which covers both `gemini` and `gemini-transcribe` — same key, same project, and neither endpoint offers a per-request opt-out flag, nor does the `gemini-transcribe` live WebSocket; OpenAI clean by default.

ElevenLabs zero-retention (`enable_logging=false`) is **enterprise-only** and gated behind `ELEVENLABS_ZERO_RETENTION` (default off) — we're on a standard plan, so it retains by default. Don't send the flag unconditionally; a standard account can have the request rejected. Grok and Mistral retain ~30 days with no self-serve opt-out (enterprise contract only).
</important>

<important if="you are releasing a new client platform, or wondering why /latency has fewer rows than the traffic suggests">

Anonymous speed data is **on by default**, so it is only collected from clients that could have turned it off. `src/lib/latency-eligibility.ts` holds the whole policy: `MIN_OPT_OUT_VERSION` maps a platform to the first release that shipped the "Share anonymous speed data" switch (macOS `2.43.0`, Windows `1.10.0`). Anything else — an older build, an unlisted platform, an unparseable version, a direct API caller, the release smoke test — is not recorded.

- A new client (iOS) contributes nothing until it is added to that map, and it should only be added once its own settings screen has the switch. Failing closed is the point.
- When a request is not recorded, `transcribe.request_done` carries `latencySkipped: 'opted_out' | 'client_too_old'`. Query that before assuming ingest is broken.
- The public copy that describes this lives in `nextjs/src/content/docs/data-privacy.mdx`, `nextjs/src/content/docs/general-settings.mdx`, and the "Who is counted" entry on `nextjs/app/[locale]/latency/page.tsx`. Change the map, change all four.
</important>

// ANONYMOUS LATENCY REPORTING
//
// Ships per-provider-attempt timings to the website, which stores them and
// aggregates them on the public /latency page. One row per attempt: a request
// that falls back from ElevenLabs to Deepgram reports two samples.
//
// Nothing identifying leaves this process — no license key, no request id, no
// IP, no transcript. See nextjs/src/db/schema/stt-latency-samples.ts for the
// stored shape and what is deliberately absent.

import { INTERNAL_SECRET_HEADER, internalSecret } from './internal-secret';
import { licenseApiBaseUrl } from './constants';
import { backgroundWork } from './background-work';
import type { ProviderUnavailableKind } from './errors';
import { flyRegion as currentFlyRegion } from './fly-machine';

/** How long the whole batch POST may take before we abandon it. */
const REPORT_TIMEOUT_MS = 5_000;

/** Matches the ingest endpoint's ceiling; one chain never comes close. */
const MAX_SAMPLES_PER_BATCH = 20;

/**
 * The only Fly app whose traffic belongs on the public page — `app` in
 * fly.prod.toml. Staging holds the same HYPERWHISPER_INTERNAL_SECRET and
 * NEXTJS_LICENSE_API_URL as prod (one Infisical value, synced to both), so
 * without this it posts into the same public table.
 */
const PUBLISHING_FLY_APP = 'hyperwhisper-transcribe';

/**
 * Derived, not re-spelled: every reason a provider attempt can fail is already
 * a ProviderUnavailableKind, plus the one case that is not an availability
 * problem at all — an upstream that answered and rejected the input
 * (ProviderInputError). Writing the members out again let the two drift.
 *
 * `quota_exhausted` is left out: the website's ingest drops a row whose kind it
 * does not know, and it deploys separately. The route maps it to a kind the
 * ingest accepts (latencyFailureKind in routes/transcribe-attempts.ts).
 *
 * Note what is NOT here: our own pre-flight rejections — a missing API key, a
 * size cap, an unsupported container. Those throw before the attempt has made a
 * single network call, and an attempt that never reached the wire is never
 * reported at all. See ProviderAttemptNetwork in providers/utils.ts.
 */
export type LatencyFailureKind = Exclude<ProviderUnavailableKind, 'quota_exhausted'> | 'input_rejected';

export interface LatencySample {
  /** Backend provider id, e.g. 'deepgram'. */
  provider: string;
  /**
   * On success, the model that actually ran; on a failed attempt, the model it
   * was attempted with, since none ran. Absent when the provider takes no model.
   */
  model?: string;
  /**
   * One attempt end to end, on the route's own clock: everything that attempt
   * spent, upload to the provider and job polling included — and nothing
   * before it, so no client upload, auth, credit check, or earlier attempt.
   */
  latencyMs: number;
  ok: boolean;
  failureKind?: LatencyFailureKind;
  /** 1-based position in the fallback chain. */
  attempt: number;
  /** Estimated clip length, the same way for every attempt. */
  audioSeconds: number;
}

// Every attempt uses the WAV payload duration when available, falling back
// to estimateAudioSeconds() in providers/utils.ts, never the adapter's
// `durationSeconds`. That estimator is content-type aware: the desktop apps
// upload 16 kHz/16-bit mono WAV (32,000 B/s), so the flat 64 kbps heuristic
// used for billing would report a 3-second dictation as ~12 seconds and file it
// under 'medium'. Neither billing nor reservation estimators are used here:
// estimateSecondsFromBytes() (64 kbps) has the wrong rate — and IS what the
// adapters fall back to when an upstream omits a duration, which is why the
// adapter's number cannot be trusted as a measurement — and
// lib/audio-duration.ts's estimateAudioSecondsFromSize() is the credit HOLD's
// size-only fallback: it assumes 8 kbps so low-bitrate audio is never
// under-reserved (#2483), which inflates a WAV's length ~32x, and it clamps to
// a 10-second floor, which would push every short clip into 'medium'. Holds
// want an over-estimate; bucketing wants the truth, applied identically to
// every row so a cell compares like with like.

// In-flight tracking for graceful shutdown. Reporting is fired without
// awaiting so it never adds wall time to the very latency it measures — which
// means a Fly machine recycle (SIGTERM on deploy/scale-down) between the
// response flush and the POST would silently drop the samples. Every batch
// registers here so the SIGTERM handler can drain before exit. Same pattern as
// inFlightDeductions in middleware/credits.ts.
const inFlightReports = backgroundWork('latency_reports');

export function drainPendingLatencyReports(timeoutMs: number): Promise<number> {
  return inFlightReports.drain(timeoutMs);
}

/**
 * Sends one transcription's whole attempt chain. Fire without awaiting, after
 * the response is already on its way to the user.
 *
 * A failure here is never allowed to affect a transcription: everything is
 * caught and logged at most once per batch.
 */
export function reportLatencySamples(samples: LatencySample[]): void {
  if (samples.length === 0) return;

  // Only a real Fly machine may publish to a public page. Off Fly — a
  // developer's laptop, a one-off container — FLY_REGION is unset, and the
  // page's region axis is derived from whatever rows exist, so an unfiltered
  // local run would raise a "Local machine" column on hyperwhisper.com. Silent
  // on purpose: running off Fly is normal here, not a misconfiguration.
  const flyRegion = currentFlyRegion();
  if (!flyRegion) return;

  // ...and only the production app. Every release runs scripts/smoke-test.ts
  // against staging first, which sends a real /transcribe per STT provider —
  // short synthetic clips, spread evenly over providers, from wherever CI's
  // machines happen to be. Those are not user transcriptions, and the page
  // says they are. Silent for the same reason as the region guard: a staging
  // machine is working correctly when it declines to publish.
  if (process.env.FLY_APP_NAME !== PUBLISHING_FLY_APP) return;

  const secret = internalSecret();
  if (!secret) {
    // Unset on a machine that has not been synced yet. Staying silent here
    // would hide a misconfiguration, so say it once per batch and move on.
    console.warn('latency_report.skipped_no_secret');
    return;
  }

  // Failures are already logged inside sendBatch.
  void inFlightReports.track(sendBatch(samples, secret, flyRegion));
}

// Ingest accepts whole seconds only. Keep rounding unless it would move a
// clip into the speed page's inclusive 10–30 second bucket.
function wholeAudioSeconds(seconds: number): number {
  const rounded = Math.max(0, Math.round(seconds));
  if (rounded === 10 && seconds < 10) return 9;
  if (rounded === 30 && seconds > 30) return 31;
  return rounded;
}

async function sendBatch(samples: LatencySample[], secret: string, flyRegion: string): Promise<void> {
  const apiBase = licenseApiBaseUrl();

  const payload = {
    samples: samples.slice(0, MAX_SAMPLES_PER_BATCH).map((sample) => ({
      provider: sample.provider,
      model: sample.model || undefined,
      flyRegion,
      latencyMs: Math.max(1, Math.round(sample.latencyMs)),
      ok: sample.ok,
      failureKind: sample.ok ? undefined : (sample.failureKind || 'unknown'),
      attempt: sample.attempt,
      audioSeconds: wholeAudioSeconds(sample.audioSeconds),
    })),
  };

  try {
    const response = await fetch(`${apiBase}/api/internal/latency`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        [INTERNAL_SECRET_HEADER]: secret,
      },
      body: JSON.stringify(payload),
      signal: AbortSignal.timeout(REPORT_TIMEOUT_MS),
    });

    if (!response.ok) {
      console.warn(JSON.stringify({
        event: 'latency_report.rejected',
        status: response.status,
        count: payload.samples.length,
      }));
      return;
    }

    // A 200 does not mean every sample landed: the ingest validator drops rows
    // it does not recognise (a provider id or failure kind the website has not
    // been taught yet) and names them in `skipped`. Reading it here is the only
    // way that ever reaches a log — otherwise a whole provider silently stops
    // appearing on the page.
    const body = await response.json().catch(() => null) as
      | { skipped?: Array<{ index: number; reason: string }> }
      | null;
    const skipped = body?.skipped;
    if (Array.isArray(skipped) && skipped.length > 0) {
      console.warn(JSON.stringify({
        event: 'latency_report.samples_skipped',
        count: payload.samples.length,
        skippedCount: skipped.length,
        reasons: [...new Set(skipped.map((entry) => entry.reason))],
      }));
    }
  } catch (error) {
    console.warn(JSON.stringify({
      event: 'latency_report.failed',
      count: payload.samples.length,
      message: error instanceof Error ? error.message : String(error),
    }));
  }
}
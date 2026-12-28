import { NextRequest, NextResponse } from "next/server";

import { timingSafeEqualSecret } from "@/lib/security/timing-safe-secret";
import { latencyIngestRateLimiter } from "@/lib/rate-limit";
import { countFailOpen } from "@/lib/rate-limit-gate";
import { bucketForSeconds } from "@/lib/latency/types";
import { KNOWN_PROVIDERS } from "@/lib/latency/providers";
import { db } from "@/src/db";
import { USE_D1 } from "@/src/db/backend";
import { insertLatencySamples } from "@/src/lib/d1/latency";
import { env } from "@/src/env/server.mjs";
import { unparseableRequestFields } from "@/src/lib/unparseable-request-fields";
import { sttLatencySamples } from "@/src/db/schema/stt-latency-samples";
import { MAX_SAMPLES_PER_REQUEST, coarseCreatedAt, validateBatch } from "./validation";

export const dynamic = "force-dynamic";

/** A 20-sample batch is a few KB. Anything larger is not a real report. */
const MAX_BODY_BYTES = 32 * 1024;

/**
 * Internal write: stores anonymous per-provider timing rows from the edge
 * transcription service. One request carries the whole fallback chain of one
 * transcription (1-3 samples), because the edge sends the batch once, after the
 * response is already flushed to the user.
 *
 * Same x-internal-secret gate (timing-safe, 401 on bad secret) as the other
 * internal routes. Rows carry no user id, key, request id, or IP — see
 * src/db/schema/stt-latency-samples.ts for what is deliberately absent.
 */
export async function POST(request: NextRequest) {
  const secret = request.headers.get("x-internal-secret");
  if (!timingSafeEqualSecret(secret, env.HYPERWHISPER_INTERNAL_SECRET)) {
    return NextResponse.json({ error: "Unauthorized" }, { status: 401 });
  }

  const declaredLength = Number(request.headers.get("content-length") ?? 0);
  if (declaredLength > MAX_BODY_BYTES) {
    return NextResponse.json({ error: "Payload too large" }, { status: 413 });
  }

  let body: unknown;
  try {
    const text = await request.text();
    if (text.length > MAX_BODY_BYTES) {
      return NextResponse.json({ error: "Payload too large" }, { status: 413 });
    }
    body = JSON.parse(text);
  } catch (err) {
    // Our own edge service sent it, so a 400 is a wire-format bug worth a line (#851).
    console.warn("latency ingest: body did not parse", {
      path: request.nextUrl.pathname,
      ...unparseableRequestFields(request, err),
    });
    return NextResponse.json({ error: "Invalid JSON" }, { status: 400 });
  }

  // The page's catalog mirror is the one list of provider ids; a provider it
  // can render is a provider this route stores. See lib/latency/providers.ts.
  const result = validateBatch(body, KNOWN_PROVIDERS);
  if (!result.ok) {
    // validateBatch's envelope reasons are fixed strings; none echoes the payload.
    console.warn("latency ingest rejected batch:", { reason: result.error });
    return NextResponse.json({ error: result.error }, { status: 400 });
  }

  // A dropped sample is a real signal, not routine noise: it usually means the
  // edge service has learned a provider or failure kind this route has not. The
  // reporter logs the same event on its side of the wire; without both, adding a
  // provider silently deletes it from the public page.
  if (result.skipped.length > 0) {
    console.warn("latency ingest skipped samples:", {
      skipped: result.skipped.length,
      received: result.skipped.length + result.samples.length,
      // Array.from, not a spread: this tsconfig targets es5, where spreading a
      // Set is a type error (TS2802) rather than a runtime one.
      reasons: Array.from(new Set(result.skipped.map((entry) => entry.reason))),
    });
  }

  // Keyed by region, not by IP: every machine in one Fly region shares an exit
  // address, so a per-IP limit would throttle the busiest region against itself.
  // This is a runaway-loop backstop, nothing more — the ceiling is far above
  // real traffic. Fails open: a rate-limiter failure must not drop the samples (#2136).
  const region = result.samples[0]?.flyRegion ?? "unknown";
  const rateLimit = await countFailOpen(
    () => latencyIngestRateLimiter.limit(region),
    "latency ingest",
  );
  if (rateLimit.limited) {
    return NextResponse.json({ error: "Rate limit exceeded" }, { status: 429 });
  }

  if (result.samples.length === 0) {
    return NextResponse.json({ inserted: 0, skipped: result.skipped });
  }

  // Hour granularity, not `defaultNow()`: an exact transaction timestamp shared
  // by every row of one multi-row INSERT is a request identifier in all but
  // name. See coarseCreatedAt().
  const createdAt = coarseCreatedAt();

  try {
    const rows = result.samples.map((sample) => ({
      provider: sample.provider,
      model: sample.model,
      flyRegion: sample.flyRegion,
      // The reported clip length is used to pick the bucket and then dropped:
      // the whole-second value is a join key this table must not hold. Three
      // attempts on one transcription carry the same audio, so they would
      // share an exact `audio_seconds` — and with `fly_region` and the coarse
      // hour beside it, grouping on those columns reassembles the request and
      // its provider chain, which is the one correlation the row promises not
      // to allow. Nothing reads the column (src/content/latency.ts selects
      // vendor, provider, model, region, count, percentiles and error rate,
      // and filters on duration_bucket), so it is stored as null rather than
      // coarsened into a second spelling of the bucket. The column stays for a
      // future, deliberate use.
      audioSeconds: null,
      // Bucketed here rather than on the page: the boundaries and the labels
      // that describe them live in one place (lib/latency/types.ts), and the
      // aggregate never has to bucket at read time. `sample.audioSeconds` is
      // never null here — validateSample rejects a sample with no clip
      // length, because it could not be compared against one that has it.
      durationBucket: bucketForSeconds(sample.audioSeconds ?? 0),
      latencyMs: sample.latencyMs,
      ok: sample.ok,
      failureKind: sample.failureKind,
      attempt: sample.attempt,
      createdAt,
    }));

    if (USE_D1) await insertLatencySamples(rows);
    else await db.insert(sttLatencySamples).values(rows);
  } catch (error) {
    // A database failure is transient and worth a retry, so it must not look
    // like a rejected payload.
    console.error("Error in latency ingest:", error);
    return NextResponse.json({ error: "Internal server error" }, { status: 500 });
  }

  return NextResponse.json({
    inserted: result.samples.length,
    skipped: result.skipped,
    max: MAX_SAMPLES_PER_REQUEST,
  });
}
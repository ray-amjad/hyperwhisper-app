import { NextRequest, NextResponse } from "next/server";
import { lt, sql } from "drizzle-orm";

import { isAuthorizedInternalCron } from "@/lib/security/internal-cron-auth";
import { db } from "@/src/db";
import { rowsAffected } from "@/src/db/dialect";
import { sttLatencySamples } from "@/src/db/schema/stt-latency-samples";

export const dynamic = "force-dynamic";
// No maxDuration: a Cloudflare cron invocation gets 15 minutes of wall time.

/** Retention promised on the public privacy page. */
const RETENTION_DAYS = 365;
/** Rows per delete. Bounded so one run can never hold a long table lock. */
const BATCH_SIZE = 5_000;
/** Batches per run. The daily cron catches up over a few days if it must. */
const MAX_BATCHES = 20;

/**
 * Deletes latency samples past the 1-year retention window.
 *
 * Runs daily from a Cloudflare cron trigger (wrangler.jsonc, worker.ts). Without this, "we keep these
 * rows for a year" would be a hope rather than a policy — and the privacy page
 * states it as a fact.
 *
 * Who may run it is lib/security/internal-cron-auth.ts.
 */
export async function GET(request: NextRequest) {
  if (!isAuthorizedInternalCron(request, "latency prune")) {
    return NextResponse.json({ error: "Unauthorized" }, { status: 401 });
  }

  const cutoff = new Date(Date.now() - RETENTION_DAYS * 24 * 60 * 60 * 1000);

  try {
    let deleted = 0;
    for (let batch = 0; batch < MAX_BATCHES; batch += 1) {
      const result = await db.delete(sttLatencySamples).where(
        sql`${sttLatencySamples.id} in (
          select ${sttLatencySamples.id} from ${sttLatencySamples}
          where ${lt(sttLatencySamples.createdAt, cutoff)}
          limit ${BATCH_SIZE}
        )`,
      );
      const count = rowsAffected(result);
      deleted += count;
      if (count < BATCH_SIZE) break;
    }

    return NextResponse.json({ deleted, cutoff: cutoff.toISOString() });
  } catch (error) {
    console.error("Error pruning latency samples:", error);
    return NextResponse.json({ error: "Internal server error" }, { status: 500 });
  }
}
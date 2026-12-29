import { NextRequest, NextResponse } from "next/server";
import { lt, sql, type Column, type SQL } from "drizzle-orm";

import { isAuthorizedInternalCron } from "@/lib/security/internal-cron-auth";
import { db } from "@/src/db";
import { rowsAffected } from "@/src/db/dialect";
import { session } from "@/src/db/schema/auth";
import { signInEmailLimits } from "@/src/db/schema/sign-in-email-limits";

export const dynamic = "force-dynamic";
// No maxDuration: a Cloudflare cron invocation gets 15 minutes of wall time.

/** Rows per delete. Bounded so one run can never hold a long table lock. */
const BATCH_SIZE = 5_000;
/** Batches per run. The daily cron catches up over a few days if it must. */
const MAX_BATCHES = 20;

async function deleteInBatches(
  table: typeof session | typeof signInEmailLimits,
  key: Column,
  expired: SQL,
): Promise<number> {
  let deleted = 0;
  for (let batch = 0; batch < MAX_BATCHES; batch += 1) {
    const result = await db.delete(table).where(
      sql`${key} in (
        select ${key} from ${table}
        where ${expired}
        limit ${BATCH_SIZE}
      )`,
    );
    const count = rowsAffected(result);
    deleted += count;
    if (count < BATCH_SIZE) break;
  }

  return deleted;
}

/**
 * Deletes sign-in sessions that have expired.
 *
 * Each session row holds the IP address and browser user agent of the
 * sign-in (Better Auth writes both on every `createSession`). Better Auth
 * deletes an expired row only when its holder comes back with that cookie on
 * a POST (`deferSessionRefresh` in src/lib/auth.ts), so a member who signs in
 * once and never returns would leave an IP address in the database for good.
 * This daily Cloudflare cron trigger (wrangler.jsonc, worker.ts) is what makes the privacy page's
 * "deleted within a day of the session expiring" true.
 *
 * `expires_at` is the live expiry: Better Auth moves it forward each time it
 * refreshes a session, so a row past it can no longer sign anyone in.
 *
 * It also deletes the address hashes of sign-in email limits that have reset
 * (src/lib/sign-in-email-limit.ts), which the same page promises.
 *
 * Who may run it is lib/security/internal-cron-auth.ts.
 */
export async function GET(request: NextRequest) {
  if (!isAuthorizedInternalCron(request, "session prune")) {
    return NextResponse.json({ error: "Unauthorized" }, { status: 401 });
  }

  const cutoff = new Date(Date.now());

  try {
    const deleted = await deleteInBatches(
      session,
      session.id,
      lt(session.expiresAt, cutoff),
    );

    await deleteInBatches(
      signInEmailLimits,
      signInEmailLimits.emailHash,
      lt(signInEmailLimits.fullAt, cutoff.getTime()),
    );

    return NextResponse.json({ deleted, cutoff: cutoff.toISOString() });
  } catch (error) {
    console.error("Error pruning expired sessions:", error);
    return NextResponse.json({ error: "Internal server error" }, { status: 500 });
  }
}

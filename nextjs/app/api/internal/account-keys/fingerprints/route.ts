import { NextRequest, NextResponse } from "next/server";

import { isAuthorizedInternalCron } from "@/lib/security/internal-cron-auth";
import { describeDbError } from "@/lib/shared/db-error";
import { fillAccountKeyFingerprints } from "@/src/lib/fill-account-key-fingerprints";

export const dynamic = "force-dynamic";

/**
 * Fills the fingerprint of every Account Key that lacks one or carries an old
 * one (#2012). A daily cron, and safe to call by hand right after a deploy.
 * `missing` and `wrong` at 0 for a few days is what says the readable keys are
 * no longer needed to find a row. The reply holds counts only.
 */
export async function GET(request: NextRequest) {
  if (!isAuthorizedInternalCron(request, "account key fingerprints")) {
    return NextResponse.json({ error: "Unauthorized" }, { status: 401 });
  }

  try {
    return NextResponse.json(await fillAccountKeyFingerprints());
  } catch (error) {
    // The statement's parameters are keys: never log the raw error.
    console.error("Account key fingerprints error:", describeDbError(error));

    return NextResponse.json(
      { error: "Internal server error" },
      { status: 500 },
    );
  }
}

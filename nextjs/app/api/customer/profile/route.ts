import { NextRequest, NextResponse } from "next/server";

import { auth } from "@/src/lib/auth";
import {
  getAccountKeysByEmail,
  getCreditBalancesForUsers,
} from "@/src/lib/db-layer";
import { describeDbError } from "@/lib/shared/db-error";
import { ACCOUNT_KEY_DELETED_STATUS } from "@/lib/account-key-limits";
import { accountKeyForSession } from "@/src/lib/session-sign-in-method";

/**
 * Customer Profile API
 *
 * Returns the authenticated customer's profile and license information.
 *
 * GET /api/customer/profile
 * Returns:
 * - user: { id, email }
 * - licenses: Array of license objects with credits
 * - totalCredits: Sum of all credits across licenses
 *
 * Only an email-proven session gets every key in full (`accountKeyForSession`);
 * a `masked` license carries the start of its key only.
 *
 * Requires authentication via Better Auth session cookie.
 */
export async function GET(req: NextRequest) {
  const session = await auth.api.getSession({ headers: req.headers });
  if (!session?.user) {
    return NextResponse.json(
      { error: "Unauthorized" },
      { status: 401 }
    );
  }
  const user = session.user;

  try {
    const userEmail = user.email?.toLowerCase() ?? "";

    // Fetch user's license keys from database
    const licenses = await getAccountKeysByEmail(userEmail);

    // Credits are pooled per account. Resolve balances by the licenses' distinct
    // owning users; each license then reports its account balance.
    const userIds = Array.from(new Set(licenses.map((l) => l.userId)));
    const creditMap = await getCreditBalancesForUsers(userIds);

    // Add credits to each license object. A key the owner deleted is not
    // listed, as on the dashboard (`customer.licensesWithCredits`).
    const licensesWithCredits = licenses
      .filter((license) => license.status !== ACCOUNT_KEY_DELETED_STATUS)
      .map((license) => {
        const visible = accountKeyForSession(license, session.session);

        return {
          id: license.id,
          key: visible.key,
          masked: visible.masked,
          status: license.status,
          created_at: license.createdAt.toISOString(),
          stripe_customer_id: visible.stripeCustomerId,
          polar_customer_id: visible.polarCustomerId,
          credits: creditMap.get(license.userId) || 0,
        };
      });

    // Total credits = the sum of the DISTINCT account balances (not a per-license
    // sum, which would double-count a multi-key account's pooled balance).
    const totalCredits = userIds.reduce(
      (sum, uid) => sum + (creditMap.get(uid) || 0),
      0
    );

    return NextResponse.json({
      user: {
        id: user.id,
        email: user.email,
      },
      licenses: licensesWithCredits,
      totalCredits,
    });
  } catch (error) {
    console.error("Profile API error:", describeDbError(error));
    return NextResponse.json(
      { error: "Internal server error" },
      { status: 500 }
    );
  }
}

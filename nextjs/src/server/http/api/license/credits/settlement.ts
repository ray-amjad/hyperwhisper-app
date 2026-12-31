import type { AccountKeyRow } from "@/src/lib/db-layer";

import { createHmac } from "node:crypto";

import { timingSafeEqualSecret } from "@/lib/security/timing-safe-secret";
import { USE_D1 } from "@/src/db/backend";
import { env } from "@/src/env/server.mjs";

// Only Cloud gets a settlement reference. Bind the stable row to BOTH its
// owner and the key admitted, so a rotation can settle but a transfer cannot.
// No validation or balance lookup accepts this in place of a license key.
export function settlementRef(
  license: AccountKeyRow,
  admittedKey: string,
  secret: string,
): string {
  const tag = createHmac("sha256", secret)
    .update(
      JSON.stringify([
        "settlement:v1",
        license.id,
        license.userId,
        admittedKey,
      ]),
    )
    .digest("hex");

  return `${license.id}.${tag}`;
}

export function settlementHeaders(
  req: Request,
  license: AccountKeyRow,
): Record<string, string> {
  const secret = req.headers.get("x-internal-secret");

  if (
    !USE_D1 ||
    !secret ||
    !timingSafeEqualSecret(secret, env.HYPERWHISPER_INTERNAL_SECRET)
  ) {
    return {};
  }

  return { "X-Credit-Settlement": settlementRef(license, license.key, secret) };
}

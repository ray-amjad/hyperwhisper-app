import { timingSafeEqualSecret } from "@/lib/security/timing-safe-secret";
import { env } from "@/src/env/server.mjs";

/** The `event` of the one line each deduction call writes; search the site's logs for it. */
export const CALLER_CHECK_EVENT = "credits.caller_check";

/**
 * How the call's `x-internal-secret` compares with the site's own.
 * `not_configured`: the site has none to compare with. `check_failed`: the
 * comparison threw.
 */
type CallerCheckResult =
  | "right"
  | "wrong"
  | "missing"
  | "not_configured"
  | "check_failed";

/** The kind of program that called, one of four fixed words, never the header itself. */
type CallerKind = "service" | "app" | "other" | "none";

function callerKind(userAgent: string | null): CallerKind {
  if (!userAgent) return "none";
  // Before the app test: a server-side runtime names itself first.
  if (/^(bun|node|undici)\b/i.test(userAgent)) return "service";
  // CFNetwork is what a macOS or iOS app sends when it sets no agent of its own.
  if (/hyperwhisper|cfnetwork/i.test(userAgent)) return "app";

  return "other";
}

function compareSecret(req: Request): CallerCheckResult {
  const expected = env.HYPERWHISPER_INTERNAL_SECRET;
  const received = req.headers.get("x-internal-secret");

  if (!expected) return "not_configured";
  if (!received) return "missing";

  return timingSafeEqualSecret(received, expected) ? "right" : "wrong";
}

/**
 * Says whether a deduction call comes from HyperWhisper Cloud (#2021), and logs
 * the answer. Only `right` may charge. It never throws, and the line holds
 * fixed words only.
 */
export function checkCaller(req: Request): CallerCheckResult {
  let result: CallerCheckResult = "check_failed";
  let caller: CallerKind = "none";
  let path = "unknown";

  try {
    path = new URL(req.url).pathname;
    caller = callerKind(req.headers.get("user-agent"));
    result = compareSecret(req);
  } catch {
    // Not the error: its message could quote what was compared.
    result = "check_failed";
  }

  const line = JSON.stringify({ event: CALLER_CHECK_EVENT, result, caller, path });

  // These two are the site's own fault, not the caller's.
  if (result === "not_configured" || result === "check_failed") console.error(line);
  else console.log(line);

  return result;
}

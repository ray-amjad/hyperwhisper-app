import { key } from "../input";

import { readBoundedText } from "@/src/lib/bounded-body";
import { licenseErrorDocs } from "@/src/lib/license-error-code";
import { isRecord } from "@/src/lib/type-guards";
import { unparseableRequestFields } from "@/src/lib/unparseable-request-fields";

/**
 * License Deactivation API (STUB)
 *
 * This endpoint is now a backwards-compatibility stub.
 * Deactivation is now handled locally in the macOS app.
 *
 * BACKWARDS COMPATIBILITY:
 * - Old macOS app versions still call this endpoint
 * - Returns success without any database changes
 *
 * NEW FLOW:
 * - New app versions handle deactivation locally (clear UserDefaults)
 * - No server-side activation tracking - fair usage policy instead
 */

/** The only field is a licence key; 16 KB is far above any real request (#2904). */
const MAX_BODY_BYTES = 16 * 1024;

export async function POST(req: Request) {
  let body: unknown;
  try {
    const text = await readBoundedText(req, MAX_BODY_BYTES);

    if (text instanceof Response) return text;
    body = JSON.parse(text);
  } catch (err) {
    console.error(
      "License deactivate: request JSON did not parse",
      unparseableRequestFields(req, err),
    );
    return Response.json(
      { success: false, error: "Invalid request body", code: "invalid_json", docs: licenseErrorDocs("invalid_json") },
      { status: 400 }
    );
  }

  const license_key =
    typeof body === "object" && body !== null && "license_key" in body
      ? body.license_key
      : undefined;

  // Trimmed before the required check, as activate and validate do (#2319).
  if (!key.safeParse(license_key).success) {
    // Same wire-format event as activate (#1299): pathname and type only.
    console.warn("License deactivate: license key missing", {
      path: new URL(req.url).pathname,
      licenseKeyType: isRecord(body) ? typeof license_key : "no-body-object",
    });

    return Response.json(
      { success: false, error: "License key is required", code: "license_key_required", docs: licenseErrorDocs("license_key_required") },
      { status: 400 }
    );
  }

  // STUB: Always return success
  // Deactivation is now local-only in the app
  return Response.json({
    success: true,
    message: "License deactivated successfully",
  });
}

/**
 * A stable `code` for each sentence the license routes answer with. The
 * sentences stay as they are because installed apps and the cloud read them
 * (`isLicenseRefusal` in hyperwhisper-cloud); a program should read the code.
 */
const LICENSE_ERROR_CODES: Record<string, string> = {
  "Too many requests. Please try again later.": "rate_limited",
  "Invalid request body": "invalid_json",
  "License key is required": "license_key_required",
  "license_key is required": "license_key_required",
  "Invalid license key": "invalid_license_key",
  "License key not found": "license_key_not_found",
  "Failed to validate license. Please try again later.": "license_check_failed",
  "Failed to get credit balance": "balance_check_failed",
  "Failed to deduct credits. Please retry.": "charge_failed",
  "Failed to deduct credits": "charge_failed",
  "Only HyperWhisper Cloud can charge credits": "cloud_only",
};

/** Where a program can look the code up. */
export function licenseErrorDocs(code: string): string {
  return `https://hyperwhisper.com/docs/cloud-errors#${code}`;
}

export function licenseErrorCode(error: string): string {
  if (error.startsWith("License is ")) return "license_not_active";
  if (error.startsWith("amount ")) return "invalid_amount";

  return LICENSE_ERROR_CODES[error] ?? "invalid_request";
}

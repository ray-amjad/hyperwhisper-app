import { redirect, type LoaderFunctionArgs } from "react-router";
import { pageLocale } from "./localized";

/**
 * /checkout — legacy purchase entry point (kept as a redirect).
 *
 * The standalone license checkout was retired: buying credits now mints the key
 * (the license IS the wallet). Native apps (macOS `LicenseManager.openPurchasePage`,
 * Windows `PurchaseUrl`) and the docs still link to `/checkout`, so this page
 * stays as a permanent redirect into the credits buy flow. A license key (if
 * present) is forwarded so existing users land on the top-up path rather than
 * minting a second key; a `code` (promo) param is preserved too. A repeated
 * parameter forwards its first value, not a comma-joined one (#2181).
 */
export function loader({ params, url }: LoaderFunctionArgs) {
  const locale = pageLocale(params);
  const query = new URLSearchParams();
  const key = url.searchParams.get("id") ?? url.searchParams.get("license_key");
  if (key) query.set("license_key", key);
  const promo = url.searchParams.get("code");
  if (promo) query.set("code", promo);
  throw redirect(`/${locale}/credits${query.size ? "?" + query : ""}`, 307);
}

export default function CheckoutPage() {
  return null;
}

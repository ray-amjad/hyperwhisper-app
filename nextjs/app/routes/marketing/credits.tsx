import { redirect, useLoaderData, type LoaderFunctionArgs } from "react-router";
import { pageLocale } from "./localized";
import { creditsMetadata } from "./credits-metadata.server";
import { PRIVATE } from "@/workers/middleware/edge-cache";
import CreditsPurchase from "@/components/credits/CreditsPurchase";
import { DuskPage } from "@/components/landing/DuskPage";

export function headers() {
  return { "Cache-Control": PRIVATE };
}

/**
 * Credits Page
 *
 * Default (no params): the guest buy-credits flow — enter an email, pick an
 * amount, and check out. The webhook mints a license key (the wallet) and emails
 * it. See components/credits/CreditsPurchase.tsx.
 *
 * Native-app deep links still carry a key. It is dropped here, and the user goes
 * to the email sign-in, then their dashboard, to top up an existing wallet:
 *   - ?license_key=HW-XXXX-XXXX-XXXX-XXXX (macOS, Windows)
 *   - ?id=HW-XXXX-XXXX-XXXX-XXXX          (legacy macOS — kept for older app versions)
 */
export async function loader({ params, url }: LoaderFunctionArgs) {
  const locale = pageLocale(params);
  const raw =
    url.searchParams.get("id") ?? url.searchParams.get("license_key") ?? "";
  if (raw.startsWith("HW-")) {
    throw redirect(
      `/${locale}/user/sign-in?returnTo=/${locale}/user/dashboard`,
      307,
    );
  }
  return { locale, metadata: await creditsMetadata(locale) };
}

export default function CreditsPage() {
  const { locale } = useLoaderData<typeof loader>();
  return (
    <DuskPage>
      <CreditsPurchase locale={locale} />
    </DuskPage>
  );
}

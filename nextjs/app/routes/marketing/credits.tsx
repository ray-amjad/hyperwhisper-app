import { redirect, useLoaderData, type LoaderFunctionArgs } from "react-router";
import { pageLocale } from "./localized";
import { creditsMetadata } from "./credits-metadata.server";
import { PRIVATE } from "@/lib/cache-control";
import { getPortalSession } from "../../lib/session.server";
import { describeLinkedAccount, findLinkedAccount } from "@/src/lib/account-link";
import { startsLikeAccountKey } from "@/src/lib/account-key-redaction";
import { SwitchAccount } from "@/components/credits/SwitchAccount";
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
 * Native-app deep links still carry a key. No page is rendered with it: every
 * such link is redirected to a URL without it. A signed-out visitor goes to the
 * email sign-in, then their dashboard, to top up an existing wallet; so does the
 * key's own signed-in owner, whom the sign-in page passes on. Anyone else who is
 * signed in comes back here with `?account=` and is asked which account they
 * mean, or they would top up the wrong one (#2936):
 *   - ?license_key=HW-XXXX-XXXX-XXXX-XXXX (macOS, Windows)
 *   - ?id=HW-XXXX-XXXX-XXXX-XXXX          (legacy macOS — kept for older app versions)
 */
export async function loader({ params, url, request }: LoaderFunctionArgs) {
  const locale = pageLocale(params);
  // Every value counts: one left unread would stay in the page's address.
  const key = [
    ...url.searchParams.getAll("id"),
    ...url.searchParams.getAll("license_key"),
  ].find(startsLikeAccountKey);
  const linkedId = url.searchParams.get("account");
  const toDashboard = `/${locale}/user/sign-in?returnTo=/${locale}/user/dashboard`;

  if (key) {
    const visitor = (await getPortalSession(request))?.user;
    const other = visitor
      ? await findLinkedAccount(key, visitor, request.headers)
      : null;

    throw redirect(other ? `/${locale}/credits?account=${other}` : toDashboard, 307);
  }

  if (linkedId) {
    const visitor = (await getPortalSession(request))?.user;

    if (!visitor) throw redirect(toDashboard, 307);
    const linked = await describeLinkedAccount(linkedId, visitor);

    if (linked.kind === "own") throw redirect(toDashboard, 307);

    return {
      locale,
      metadata: await creditsMetadata(locale),
      currentEmail: visitor.email,
      linked,
    };
  }

  return { locale, metadata: await creditsMetadata(locale) };
}

export default function CreditsPage() {
  const { locale, linked, currentEmail } = useLoaderData<typeof loader>();
  return (
    <DuskPage>
      {linked ? (
        <SwitchAccount currentEmail={currentEmail} linked={linked} locale={locale} />
      ) : (
        <CreditsPurchase locale={locale} />
      )}
    </DuskPage>
  );
}

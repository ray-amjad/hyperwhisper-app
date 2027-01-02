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
 * The macOS and Windows apps open `?account=<account_ref>`, from
 * `GET /api/license/credits`, or `?account=unknown` when they could not get one.
 * A signed-out visitor goes to the email sign-in, then their dashboard, to top
 * up an existing wallet; so does the account's own signed-in owner, whom the
 * sign-in page passes on. Anyone else who is signed in is asked which account
 * they mean, or they would top up the wrong one (#2936).
 *
 * Older app versions send the key instead. No page is rendered with it: every
 * such link is redirected to the sign-in page or to `?account=`:
 *   - ?license_key=HW-XXXX-XXXX-XXXX-XXXX (macOS, Windows)
 *   - ?id=HW-XXXX-XXXX-XXXX-XXXX          (legacy macOS)
 */
export async function loader({ params, url, request }: LoaderFunctionArgs) {
  const locale = pageLocale(params);
  // Every value counts: one left unread would stay in the page's address.
  const key = [
    ...url.searchParams.getAll("id"),
    ...url.searchParams.getAll("license_key"),
  ].find(startsLikeAccountKey);
  const linkedId = url.searchParams.get("account");
  const code = url.searchParams.get("code") || undefined;
  const promo = code ? new URLSearchParams({ code }).toString() : "";
  const dashboard = `/${locale}/user/dashboard${promo ? "?" + promo : ""}`;
  // Nest only the promo in returnTo. The key must leave the URL here.
  const returnTo = promo ? encodeURIComponent(dashboard) : dashboard;
  const signIn = `/${locale}/user/sign-in?returnTo=${returnTo}`;

  if (key) {
    // Counts the links of older app versions. Nothing about the link itself.
    console.log(JSON.stringify({ event: "credits_page.key_link" }));

    const visitor = (await getPortalSession(request))?.user;
    const other = visitor
      ? await findLinkedAccount(key, visitor, request.headers)
      : null;

    if (!other) throw redirect(signIn, 307);
    const query = new URLSearchParams({ account: other });
    if (code) query.set("code", code);

    throw redirect(`/${locale}/credits?${query}`, 307);
  }

  if (linkedId) {
    const visitor = (await getPortalSession(request))?.user;

    if (!visitor) throw redirect(signIn, 307);
    const linked = await describeLinkedAccount(linkedId, visitor);

    if (linked.kind === "own") throw redirect(signIn, 307);

    return {
      locale,
      metadata: await creditsMetadata(locale),
      currentEmail: visitor.email,
      links: { dashboard, signIn },
      linked,
    };
  }

  return {
    locale,
    metadata: await creditsMetadata(locale),
    ...(code ? { code } : {}),
  };
}

export default function CreditsPage() {
  const data = useLoaderData<typeof loader>();
  const { locale, linked, currentEmail, links } = data;
  const code = "code" in data ? data.code : undefined;

  return (
    <DuskPage>
      {linked ? (
        <SwitchAccount
          currentEmail={currentEmail}
          linked={linked}
          links={links}
        />
      ) : (
        <CreditsPurchase code={code} locale={locale} />
      )}
    </DuskPage>
  );
}

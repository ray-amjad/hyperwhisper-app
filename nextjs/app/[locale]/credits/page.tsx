import type { Metadata } from "next";

import { getTranslations } from "next-intl/server";
import { redirect } from "next/navigation";

import { firstParam } from "./first-param";

import CreditsPurchase from "@/components/credits/CreditsPurchase";
import { SwitchAccount } from "@/components/credits/SwitchAccount";
import { DuskPage } from "@/components/landing/DuskPage";
import { localizedPageMetadata } from "@/lib/localized-page-metadata";
import {
  describeLinkedAccount,
  findLinkedAccount,
} from "@/src/lib/account-link";
import { startsLikeAccountKey } from "@/src/lib/account-key-redaction";
import { getPortalSession } from "@/src/lib/auth";

type Props = {
  params: Promise<{ locale: string }>;
};

const localizedMetadata = localizedPageMetadata({ path: "/credits" });

// The page's own title and description, from the strings the page renders as
// its heading (#707). Without them it fell back to the home page's title and
// description.
export async function generateMetadata({ params }: Props): Promise<Metadata> {
  const metadata = await localizedMetadata({ params });
  const { locale } = await params;
  const t = await getTranslations({ locale, namespace: "buyCredits" });

  return {
    ...metadata,
    title: t("title"),
    description: t("subtitle"),
  };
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
export default async function CreditsPage({
  params,
  searchParams,
}: {
  params: Promise<{ locale: string }>;
  searchParams: Promise<Record<string, string | string[] | undefined>>;
}) {
  const { locale } = await params;
  const { id, license_key, account } = await searchParams;
  // Every value counts: one left unread would stay in the page's address.
  const key = [id, license_key]
    .flat()
    .find((value) => value !== undefined && startsLikeAccountKey(value));

  const linkedId = firstParam(account);
  const toDashboard = `/${locale}/user/sign-in?returnTo=/${locale}/user/dashboard`;

  if (key) {
    const visitor = (await getPortalSession())?.user;
    const other = visitor ? await findLinkedAccount(key, visitor) : null;

    redirect(other ? `/${locale}/credits?account=${other}` : toDashboard);
  }

  if (linkedId) {
    const visitor = (await getPortalSession())?.user;

    if (!visitor) redirect(toDashboard);
    const linked = await describeLinkedAccount(linkedId, visitor);

    if (linked.kind === "own") redirect(toDashboard);

    return (
      <DuskPage>
        <SwitchAccount
          currentEmail={visitor.email}
          linked={linked}
          locale={locale}
        />
      </DuskPage>
    );
  }

  return (
    <DuskPage>
      <CreditsPurchase locale={locale} />
    </DuskPage>
  );
}

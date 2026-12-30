import type { LinkedAccount } from "@/src/lib/account-link";

import { getTranslations } from "next-intl/server";

import { SwitchAccountActions } from "./SwitchAccountActions";

import { PageHero, delay } from "@/components/landing/DuskPage";
import { WRAP } from "@/components/landing/dusk";
import { GLASS, LABEL, SECTION } from "@/components/landing/dusk-pages";

/**
 * Asks a signed-in visitor which account to top up, when the app's link does
 * not carry one of their own keys (#2936). `linked` holds masked values only.
 */
export async function SwitchAccount({
  locale,
  currentEmail,
  linked,
}: {
  locale: string;
  currentEmail: string;
  linked: Exclude<LinkedAccount, { kind: "own" }>;
}) {
  const t = await getTranslations({ locale, namespace: "switchAccount" });

  return (
    <>
      <PageHero
        lead={linked.kind === "other" ? t("otherAccount") : t("unconfirmed")}
        title={t("title")}
      />
      <section className={SECTION}>
        <div className={`${WRAP} dusk-enter`} style={delay(240)}>
          <div className={`${GLASS} mx-auto max-w-[520px] p-6 sm:p-8`}>
            <dl className="space-y-5">
              {linked.kind === "other" ? (
                <Account
                  detail={linked.key}
                  email={linked.email}
                  label={t("linkAccount")}
                />
              ) : null}
              <Account email={currentEmail} label={t("currentAccount")} />
            </dl>
            <SwitchAccountActions locale={locale} />
          </div>
        </div>
      </section>
    </>
  );
}

/** Addresses and keys read left to right in every language. */
function Account({
  label,
  email,
  detail,
}: {
  label: string;
  email: string;
  detail?: string;
}) {
  return (
    <div>
      <dt className={LABEL}>{label}</dt>
      <dd className="mt-1.5 text-base text-white [overflow-wrap:anywhere]">
        <bdi dir="ltr">{email}</bdi>
      </dd>
      {detail ? (
        <dd className="mt-0.5 text-sm text-[var(--dusk-mute)]">
          <bdi dir="ltr">{detail}</bdi>
        </dd>
      ) : null}
    </div>
  );
}

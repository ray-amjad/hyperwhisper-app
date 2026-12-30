"use client";

import { Link } from "react-router";
import { useState } from "react";
import { useTranslations } from "use-intl";

import { ErrorReveal } from "@/components/ErrorReveal";
import { BTN_GLASS, BTN_LG, BTN_WHITE } from "@/components/landing/dusk";
import { authClient } from "@/src/lib/auth-client";
import { createSignOutHandler } from "@/src/lib/sign-out";

/** The two answers to "which account?" (`SwitchAccount`). */
export function SwitchAccountActions({ locale }: { locale: string }) {
  const t = useTranslations("switchAccount");
  const [switching, setSwitching] = useState(false);
  const [failed, setFailed] = useState(false);
  const dashboard = `/${locale}/user/dashboard`;

  const handleSwitch = createSignOutHandler({
    signOut: () => authClient.signOut(),
    navigate: (destination) => {
      window.location.href = destination;
    },
    setBusy: setSwitching,
    // Its message is English; this page says it in the visitor's language.
    setError: (message) => setFailed(message !== null),
    redirectTo: `/${locale}/user/sign-in?returnTo=${dashboard}`,
  });

  return (
    <div className="mt-7">
      <ErrorReveal gap="pb-4">
        {failed ? (
          <p className="text-sm text-red-300" role="alert">
            {t("switchFailed")}
          </p>
        ) : null}
      </ErrorReveal>
      <div className="space-y-3">
        <button
          aria-describedby="switch-help"
          className={`${BTN_WHITE} ${BTN_LG} w-full disabled:cursor-not-allowed disabled:opacity-50`}
          disabled={switching}
          type="button"
          onClick={() => {
            void handleSwitch();
          }}
        >
          {switching ? t("switching") : t("switch")}
        </button>
        <Link className={`${BTN_GLASS} ${BTN_LG} w-full`} to={dashboard}>
          {t("stay")}
        </Link>
      </div>
      <p
        className="mt-4 text-center text-[13px] text-[var(--dusk-mute)]"
        id="switch-help"
      >
        {t("switchHelp")}
      </p>
    </div>
  );
}

"use client";

import { useEffect, useState } from "react";
import { useTranslations } from "next-intl";

import { ErrorReveal } from "@/components/ErrorReveal";
import { BTN_GLASS, BTN_LG, BTN_WHITE } from "@/components/landing/dusk";
import { withoutAccountKeyParams } from "@/src/lib/account-key-redaction";
import { authClient } from "@/src/lib/auth-client";
import { createSignOutHandler } from "@/src/lib/sign-out";

/** The two answers to "which account?" (`SwitchAccount`). */
export function SwitchAccountActions({ locale }: { locale: string }) {
  const t = useTranslations("switchAccount");
  const [switching, setSwitching] = useState(false);
  const [failed, setFailed] = useState(false);
  const dashboard = `/${locale}/user/dashboard`;

  // The key has done its job on the server. It is a credential: take it out of
  // the address bar and the browser history (#1897). An odd-shaped key in the
  // legacy `id` is one that `withoutAccountKeyParams` does not recognise.
  useEffect(() => {
    const url = new URL(window.location.href);

    url.searchParams.delete("id");
    window.history.replaceState(
      window.history.state,
      "",
      withoutAccountKeyParams(url.href),
    );
  }, []);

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
        {/* A full page load, so nothing of the link stays in the router. */}
        <a className={`${BTN_GLASS} ${BTN_LG} w-full`} href={dashboard}>
          {t("stay")}
        </a>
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

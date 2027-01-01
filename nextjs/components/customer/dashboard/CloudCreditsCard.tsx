import { useState } from "react";
import { useLocale, useTranslations } from "use-intl";

import CloudCreditsCardView, {
  type CloudCreditsTierView,
} from "./CloudCreditsCardView";

import {
  MIN_CREDIT_DOLLARS,
  MAX_CREDIT_DOLLARS,
  CREDITS_PER_DOLLAR,
  validateCreditPurchaseAmount,
} from "@/src/server/http/api/checkout/credits/validation";
import { watchForAbandonedRedirect } from "@/src/lib/abandoned-redirect";
import { loadPostHog } from "@/src/lib/posthog-client";
import {
  createBuyCreditsHandler,
  type BuyCreditsTier,
} from "@/src/lib/buy-credits";

interface CloudCreditsCardProps {
  totalCredits: number;
  totalMinutesRemaining: number;
  creditsPerMinute: number;
  /** Row id of the Account Key to buy credits for (the first usable one). */
  topUpKeyId: string | null;
  code?: string;
}

const CREDIT_TIERS = [
  { amount: 5, credits: 5 * CREDITS_PER_DOLLAR },
  { amount: 10, credits: 10 * CREDITS_PER_DOLLAR },
] as const;

// `loadPostHog` answers null when `NEXT_PUBLIC_POSTHOG_KEY` is absent. The
// report is async (#918), so the seam's try/catch no longer sees a stubbed
// `captureException` throw; the try/catch here stands in for it, and the
// promise never rejects, so the `void` at the call site leaves no unhandled
// rejection.
async function reportToPostHog(
  thrown: unknown,
  properties: Record<string, unknown>,
): Promise<void> {
  try {
    const posthog = await loadPostHog();

    posthog?.captureException(thrown, properties);
  } catch {
    // A failed report must never surface as a second error.
  }
}

/**
 * Cloud Credits Card
 *
 * Displays total cloud credits across all licenses and buy credits buttons.
 *
 * This is the STATEFUL half only. Every byte it renders lives in
 * `CloudCreditsCardView`, which holds no hooks — see the note there for why the
 * split exists (#737): a hook-free view can be called as a function in a test,
 * so the tier buttons' `onClick`, the busy state and the failed state are all
 * reachable, and none of them are reachable through `renderToStaticMarkup`.
 *
 * Because the View can call no hook, this half also PRE-FORMATS every
 * translated string, including the parameterised per-tier ones, and hands them
 * down as plain strings.
 */
export default function CloudCreditsCard({
  totalCredits,
  totalMinutesRemaining,
  creditsPerMinute,
  topUpKeyId,
  code,
}: CloudCreditsCardProps) {
  const t = useTranslations("cloudCreditsCard");
  const locale = useLocale();
  // The two failure strings are the sibling `/credits` form's, reused verbatim:
  // they already exist, already translated, in all 40 files under `messages/`.
  // #737 asked for a new key; this declines that and adds none.
  const tBuyCredits = useTranslations("buyCredits");
  // loadingTier holds the dollar amount of the in-flight checkout, or the
  // sentinel "custom" while the custom-amount checkout is being created.
  const [loadingTier, setLoadingTier] = useState<BuyCreditsTier | null>(null);
  // The message from a checkout the server refused, or `null`. Before #737
  // this state did not exist and a refusal was shown to nobody.
  const [error, setError] = useState<string | null>(null);
  const [showCustom, setShowCustom] = useState(false);
  const [customAmount, setCustomAmount] = useState("");

  const getMinutesForCredits = (credits: number) =>
    creditsPerMinute > 0 ? Math.floor(credits / creditsPerMinute) : null;

  const customValid =
    validateCreditPurchaseAmount(Number(customAmount)) === null;

  const tiers: CloudCreditsTierView[] = CREDIT_TIERS.map((tier) => {
    const minutes = getMinutesForCredits(tier.credits);

    return {
      amount: tier.amount,
      creditsLabel: t("creditsCount", { count: tier.credits }),
      minutesLabel: minutes ? t("minutes", { minutes }) : null,
    };
  });

  // Built in the render body, not in a `useEffect` and not inline in `onClick`.
  // Two things depend on that: the wiring is visible to a test that can render
  // this component but cannot click it (`tests/user-header-sign-out.test.ts` is
  // the precedent), and the `setError` below is reachable during this
  // component's own render, which is the only way this repo can prove a
  // refusal message actually reaches the screen — see
  // `tests/cloud-credits-card-error-state.test.ts`. Move this call and that
  // test goes red. Every rule about when to navigate, what to show and when to
  // clear the busy flag lives in the factory — see `src/lib/buy-credits.ts`.
  const handleBuyCredits = createBuyCreditsHandler({
    // Nullable, and passed straight through: the factory owns the no-licence
    // refusal so no component can forget it.
    accountKeyId: topUpKeyId,
    code,
    // NOT the bare global `fetch`. Passed as a value it loses its `this` and
    // throws `Illegal invocation` in the browser.
    fetchImpl: (input, init) => fetch(input, init),
    // The only `window` in this flow. The seam must never grow one.
    navigate: (destination) => {
      window.location.href = destination;
    },
    // The properties come from the seam, which keeps the licence key out of
    // them: this app's PostHog init has no redaction (#739).
    reportError: (thrown, properties) => {
      void reportToPostHog(thrown, properties);
    },
    setBusy: setLoadingTier,
    setError,
    // The busy flag's SECOND owner, and the card's other `window` reference.
    // The seam deliberately keeps the flag set once a redirect is scheduled,
    // so that it is not re-armed mid-navigation; this is what brings the
    // buttons back on the ONE abandonment a browser actually signals — Back
    // from Stripe, with this document restored out of the bfcache and this
    // `useState` still holding the tier. Escape and an unreachable Stripe host
    // signal nothing at all, and #947 review round 2 chose to leave those with
    // a dead card rather than release them on a clock that also fires on a
    // slow-but-real redirect. The whole trade is written out in
    // `src/lib/abandoned-redirect.ts`; read it before adding a timer here.
    onRedirectScheduled: (release) => {
      watchForAbandonedRedirect(window, release);
    },
    checkoutErrorMessage: tBuyCredits("errorCheckout"),
    genericErrorMessage: tBuyCredits("errorGeneric"),
  });

  return (
    <CloudCreditsCardView
      canTopUp={topUpKeyId !== null}
      customAmount={customAmount}
      customValid={customValid}
      error={error}
      labels={{
        title: t("title"),
        // ONE decision, in ONE place (#947 review round 1, finding 2). It used
        // to be two: this wrapper always interpolated the string and the View
        // separately decided whether to paint it from its own
        // `totalMinutesRemaining > 0`. Two owners of one rule are two ways to
        // disagree, and a caller that painted the label without re-running the
        // test would show `~0 minutes remaining`. `tier.minutesLabel` two
        // lines above already had the right shape; this now matches it.
        minutesRemaining:
          totalMinutesRemaining > 0
            ? t("minutesRemaining", { minutes: totalMinutesRemaining })
            : null,
        custom: t("custom"),
        customSub: t("customSub"),
        topUp: t("topUp"),
      }}
      loadingTier={loadingTier}
      locale={locale}
      maxAmount={MAX_CREDIT_DOLLARS}
      minAmount={MIN_CREDIT_DOLLARS}
      showCustom={showCustom}
      tiers={tiers}
      totalCredits={totalCredits}
      onBuy={(amount, tier) => {
        void handleBuyCredits(amount, tier);
      }}
      onCustomAmountChange={setCustomAmount}
      onToggleCustom={() => setShowCustom((v) => !v)}
    />
  );
}

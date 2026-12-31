import { useState } from "react";
import { useLocale, useTranslations } from "use-intl";
import { useQuery } from "@tanstack/react-query";
import * as customer from "@/src/lib/api/customer";
import { formatDate, intlLocale } from "@/lib/format-date";
import { CARD, FOCUS_RING, LABEL, LINK_ACCENT } from "@/components/user/panel-styles";

/**
 * Credit History Card
 *
 * Lists the user's paid credit-pack purchases (top-ups and mints), newest-first,
 * with the amount, purchase date, expiry, refunds and balance per grant.
 * Paid packs only — free/included bundles are not shown here.
 *
 * Expired grants sort after the live ones, and only the first
 * `COLLAPSED_GRANTS` show until "Show all" is pressed, so a long history does
 * not push Billing off the page (#1664).
 *
 * Its query settles after the dashboard's own, so the card grows its slot open
 * (`.t-cell-reveal`, #865) instead of pushing the cards below it down in one
 * frame, unless its data was already cached. `gap` is the space it has above
 * it: it sits inside the clip, so it grows with the tween and a hidden card
 * takes no space.
 */
/** Purchases shown before "Show all" is pressed (#1664). */
export const COLLAPSED_GRANTS = 5;

export default function CreditHistoryCard({ gap }: { gap?: string }) {
  const t = useTranslations("accountDashboard");
  const locale = intlLocale(useLocale());
  const { data, isLoading, error } = useQuery(customer.creditHistory());
  // Grow open only when the card arrives after a wait; a remount with cached
  // data shows it at once.
  const [revealOnArrival] = useState(isLoading);
  const [showAll, setShowAll] = useState(false);

  // Hide the card entirely when there's nothing to show (no purchases yet).
  if (isLoading || error) return null;
  if (!data || data.grants.length === 0) return null;

  // The server sends newest-first; a stable sort keeps that order within the
  // live and the expired groups.
  const grants = [...data.grants].sort(
    (a, b) => Number(a.expired) - Number(b.expired),
  );
  const hidden = grants.length - COLLAPSED_GRANTS;
  const shown =
    showAll || hidden <= 0 ? grants : grants.slice(0, COLLAPSED_GRANTS);

  return (
    <div className={revealOnArrival ? "t-cell-reveal" : undefined}>
      <div>
        <div className={gap}>
          <div className={`${CARD} p-5 sm:p-6`}>
            <p className={`${LABEL} mb-2`}>{t("purchases")}</p>

            <div className="divide-y divide-[var(--dusk-line)]">
              {shown.map((grant) => {
                // A partial refund can close a pack if the rest was already spent.
                const fullyRefunded =
                  grant.refundedAmount > 0
                    ? grant.refundedAmount >= grant.originalAmount
                    : grant.status === "refunded";

                return (
                  <div
                    key={grant.id}
                    className="flex items-center justify-between gap-4 py-3 last:pb-0"
                  >
                    <div className="min-w-0">
                      {/* <bdi> keeps the English number-and-word order on an RTL page (#1659). */}
                      <p className="text-[var(--dusk-ink)] font-medium tabular-nums">
                        <bdi>{t("credits", { count: grant.originalAmount })}</bdi>
                      </p>
                      <p className="text-xs text-[var(--dusk-dim)] mt-0.5">
                        <bdi>
                          {formatDate(grant.createdAt, locale)}
                          {grant.expiresAt && !fullyRefunded && (
                            <>
                              {" · "}
                              {grant.expired ? (
                                <span className="text-rose-300">
                                  {t("expired", { date: formatDate(grant.expiresAt, locale) })}
                                </span>
                              ) : (
                                <span>{t("expires", { date: formatDate(grant.expiresAt, locale) })}</span>
                              )}
                            </>
                          )}
                        </bdi>
                      </p>
                      {grant.refundedAmount > 0 && !fullyRefunded && (
                        <p className="text-sm text-[var(--dusk-mute)] tabular-nums">
                          <bdi>
                            {t("creditsRefunded", {
                              count: grant.refundedAmount,
                            })}
                          </bdi>
                        </p>
                      )}
                    </div>
                    <div className="text-right shrink-0">
                      <p className="text-sm text-[var(--dusk-mute)] tabular-nums">
                        {fullyRefunded ? (
                          <bdi>{t("refunded")}</bdi>
                        ) : (
                          <bdi>
                            {t("creditsLeft", {
                              count: grant.expired ? 0 : grant.remainingAmount,
                            })}
                          </bdi>
                        )}
                      </p>
                    </div>
                  </div>
                );
              })}
            </div>
            {hidden > 0 ? (
              <button
                aria-expanded={showAll}
                className={`mt-3 rounded text-sm ${FOCUS_RING} ${LINK_ACCENT}`}
                type="button"
                onClick={() => setShowAll((prev) => !prev)}
              >
                {showAll ? t("showFewer") : t("showAll", { count: grants.length })}
              </button>
            ) : null}
          </div>
        </div>
      </div>
    </div>
  );
}

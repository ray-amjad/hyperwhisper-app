import { useTranslations } from "use-intl";
import { ApiError } from "@/src/lib/api/errors";
import { useQuery, useMutation } from "@tanstack/react-query";
import * as customer from "@/src/lib/api/customer";
import { ErrorMessage } from "@/components/ui/ErrorMessage";
import { Spinner } from "@/components/ui/Spinner";
import { BTN_SECONDARY, CARD, LABEL } from "@/components/user/panel-styles";

interface BillingCardProps {
  /** This session was proven by email, so the server opens the portal for it. */
  emailProven: boolean;
  /** Shown instead of the Stripe button, or when the server refuses it. */
  needsEmailNote: string;
}

export default function BillingCard({
  emailProven,
  needsEmailNote,
}: BillingCardProps) {
  const t = useTranslations("accountDashboard");
  const { data: billing } = useQuery(customer.billingProviders());
  const stripePortalMutation = useMutation({
    mutationFn: customer.stripePortalUrl,
    onSuccess: (data) => window.open(data.url, "_blank"),
  });

  const error = stripePortalMutation.error;
  const code = error instanceof ApiError ? error.code : null;

  return (
    <div className={`${CARD} p-5 sm:p-6`}>
      <p className={`${LABEL} mb-3.5`}>{t("billing")}</p>
      <div className="flex flex-wrap gap-3">
        {billing?.hasStripe && !emailProven && (
          <p className="text-sm text-[var(--dusk-mute)]">{needsEmailNote}</p>
        )}
        {billing?.hasStripe && emailProven && (
          <button
            onClick={() => stripePortalMutation.mutate()}
            disabled={stripePortalMutation.isPending}
            className={BTN_SECONDARY}
          >
            {stripePortalMutation.isPending && (
              <Spinner className="w-4 h-4" label={t("opening")} />
            )}
            {t("portal", { provider: "Stripe" })}
          </button>
        )}
        {billing?.hasPolar && (
          <a
            href="https://polar.sh/hyperwhisper/portal"
            target="_blank"
            rel="noopener noreferrer"
            className={BTN_SECONDARY}
          >
            {t("portal", { provider: "Polar" })}
          </a>
        )}
      </div>
      {error && (
        <ErrorMessage className="mt-2.5">
          {code === "FORBIDDEN"
            ? needsEmailNote
            : code === "NOT_FOUND"
              ? t("noStripeHistory")
              : t("portalFailed")}
        </ErrorMessage>
      )}
    </div>
  );
}

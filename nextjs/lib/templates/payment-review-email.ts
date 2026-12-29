import {
  card,
  companyFooterText,
  emailDocument,
  infoPanel,
  primaryButton,
} from "./email-layout";
import { escapeHtml } from "./escape-html";

import type { ACCOUNT_NOT_FOUND, PaymentReview } from "@/src/lib/payment-reviews";

// Its own copy, held to the type: the templates load no database code.
const NOT_FOUND: typeof ACCOUNT_NOT_FOUND = "account_not_found";

/** To an admin, never to a customer (#3020). */
export interface PaymentReviewEmailData extends PaymentReview {
  adminEmail: string;
  /** The account's address, or the checkout's when no account was found. */
  customerEmail: string | null;
  paymentIntentId: string | null;
}

function amountText({ amountTotal, currency }: PaymentReview): string {
  if (amountTotal === null || amountTotal === undefined || !currency) {
    return "unknown";
  }

  return new Intl.NumberFormat("en-US", {
    style: "currency",
    currency: currency.toUpperCase(),
  }).format(amountTotal / 100);
}

/** What happened, in one sentence, then the facts, then what can be done. */
function parts(data: PaymentReviewEmailData) {
  const missing = data.reason === NOT_FOUND;

  return {
    summary: missing
      ? "A customer paid for a top-up, but no account was found for it. The credits were not added and the payment was not refunded."
      : `A customer paid for a top-up on an Account Key that is ${data.reason}. The credits were not added and the payment was not refunded.`,
    facts: [
      ["Customer", data.customerEmail ?? "unknown"],
      ["Paid", amountText(data)],
      ["Credits bought", data.creditAmount.toLocaleString("en-US")],
      ["Account Key", data.keyHint ?? "unknown"],
      ["Key status", missing ? "account not found" : data.reason],
      ["Key row", data.accountKeyId ?? "none"],
      ["Checkout session", data.stripeSessionId],
    ] as const,
    next: "Refund the payment in Stripe, or add the credits by hand. Credits only work once the customer has a working key, so grant one first if they have none. Nothing more happens by itself, and you get this email once.",
    // A test-mode payment opens under the same address once test mode is on.
    url: data.paymentIntentId
      ? `https://dashboard.stripe.com/payments/${encodeURIComponent(data.paymentIntentId)}`
      : "https://dashboard.stripe.com/payments",
  };
}

export const paymentReviewEmailHtml = (data: PaymentReviewEmailData) => {
  const { summary, facts, next, url } = parts(data);
  const rows = facts
    .map(
      ([name, value]) =>
        `            <p style="margin: 0 0 4px 0; color: #1e40af; font-size: 14px;">${name}: <strong>${escapeHtml(value)}</strong></p>`,
    )
    .join("\n");

  return emailDocument({
    title: "A paid top-up needs your decision",
    content: card(`        <h1 style="color: #2563eb; margin-top: 0; margin-bottom: 16px; font-size: 24px;">A paid top-up needs your decision</h1>
        <p style="margin-bottom: 16px; color: #4b5563;">${escapeHtml(summary)}</p>

${infoPanel(rows)}

        <p style="margin-bottom: 16px; color: #4b5563;">${next}</p>
        <p style="margin: 24px 0 0 0;">${primaryButton(url, "Open in Stripe")}</p>`),
    footerNote: `This email was sent to ${escapeHtml(data.adminEmail)} because the account is a HyperWhisper admin.`,
  });
};

export const paymentReviewEmailText = (data: PaymentReviewEmailData) => {
  const { summary, facts, next, url } = parts(data);

  return `
A paid top-up needs your decision

${summary}

${facts.map(([name, value]) => `${name}: ${value}`).join("\n")}

${next}

${url}

This email was sent to ${data.adminEmail} because the account is a HyperWhisper admin.

${companyFooterText()}
`;
};

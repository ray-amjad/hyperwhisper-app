"use client";

import { useTranslations } from "use-intl";

import RotateAccountKeyView, { issueRefusal } from "./RotateAccountKeyView";
import { useKeyAction } from "./use-key-action";

import { MAX_LIVE_ACCOUNT_KEYS } from "@/lib/account-key-limits";
import { ApiError } from "@/src/lib/api/errors";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import * as customer from "@/src/lib/api/customer";

interface IssueAccountKeyControlProps {
  /**
   * Whether this browser's session was proven by email (magic link). A session
   * opened with a key cannot add one, so the control offers an emailed
   * sign-in link instead of the confirmation.
   */
  emailProven: boolean;
  /** The account's address, where that link is sent. */
  email: string;
  /**
   * How many live (`granted`) keys the account holds now. The dashboard only
   * renders this control when it is at least 1; at the cap the button is
   * disabled with the reason.
   */
  liveKeyCount: number;
  /** Hands over the new key, for the one time it is shown. */
  onIssued: (made: { id: string; key: string }) => void;
  /**
   * The card's one success line, if this control posted it (see
   * `key-card-notice.ts`), and how to post or clear it.
   */
  notice: string | null;
  onNotice: (text: string | null) => void;
}

/**
 * The "Add a new key" control at the foot of the Account Keys card: a
 * confirmation, the `customer.issueAccountKey` mutation, the email step-up
 * and the translated copy. The markup is `RotateAccountKeyView`.
 *
 * After an issue the full new key goes to the dashboard (`onIssued`), which
 * shows it once, and the list, which holds only the start of each key, is
 * refetched.
 *
 * What each refusal leaves on screen is `issueRefusal` in the view.
 */
export default function IssueAccountKeyControl({
  emailProven,
  email,
  liveKeyCount,
  onIssued,
  notice,
  onNotice,
}: IssueAccountKeyControlProps) {
  const t = useTranslations("licenseKeysCard");
  const utils = useQueryClient();
  const { phase, setPhase, error, onRefusal, viewHandlers } = useKeyAction({
    email,
    emailProven,
    onNotice,
    linkSentKey: "issueLinkSent",
  });

  const issue = useMutation({
    mutationFn: customer.issueAccountKey,
    onSuccess: (data) => {
      void utils.invalidateQueries(customer.licensesWithCredits());
      setPhase("idle");
      onNotice(t("issued"));
      onIssued({ id: data.id, key: data.key });
    },
    onError: (err) => {
      onRefusal(issueRefusal(err instanceof ApiError ? err.code : undefined), { max: MAX_LIVE_ACCOUNT_KEYS });
    },
  });

  const disabledReason =
    liveKeyCount >= MAX_LIVE_ACCOUNT_KEYS
      ? t("issueCap", { max: MAX_LIVE_ACCOUNT_KEYS })
      : null;

  return (
    <RotateAccountKeyView
      disabledReason={disabledReason}
      // The reason already says it once the list is refetched.
      error={disabledReason && phase === "idle" ? null : error}
      idPrefix="issue-key"
      labels={{
        rotate: t("issue"),
        confirmTitle: t("issueConfirmTitle"),
        confirmBody: t("issueConfirmBody"),
        confirm: t("issueConfirm"),
        cancel: t("cancel"),
        rotating: t("issuing"),
        verifyTitle: t("verifyTitle"),
        verifyBody: t("issueVerifyBody"),
        sendLink: t("sendLink"),
        sendingLink: t("sendingLink"),
      }}
      licenseId="account"
      notice={notice}
      phase={phase}
      {...viewHandlers(() => issue.mutate(), issue.isPending)}
    />
  );
}

"use client";

import { useTranslations } from "use-intl";

import RotateAccountKeyView, { rotateRefusal } from "./RotateAccountKeyView";
import { useKeyAction } from "./use-key-action";

import { ApiError } from "@/src/lib/api/errors";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import * as customer from "@/src/lib/api/customer";

interface RotateAccountKeyControlProps {
  license: { id: string; key: string };
  /**
   * Whether this browser's session was proven by email (magic link). A session
   * opened with the key itself cannot rotate it, so the control offers an
   * emailed sign-in link instead of the confirmation.
   */
  emailProven: boolean;
  /** The account's address, where that link is sent. */
  email: string;
  /** Hands over the new key, for the one time it is shown. */
  onRotated: (made: { id: string; key: string }) => void;
  /**
   * The card's one success line, if this control posted it (see
   * `key-card-notice.ts`), and how to post or clear it.
   */
  notice: string | null;
  onNotice: (text: string | null) => void;
}

/**
 * The stateful half of the rotate control: the confirmation step, the
 * `customer.rotateAccountKey` mutation, the email step-up, and the translated
 * copy. The markup is `RotateAccountKeyView`, which holds no hooks; the
 * step-up state is `useKeyAction`.
 *
 * After a rotation the full new key goes to the dashboard (`onRotated`), which
 * shows it once, and the `licensesWithCredits` list, which holds only the start
 * of each key, is refetched.
 *
 * What each refusal leaves on screen is `rotateRefusal` in the view.
 */
export default function RotateAccountKeyControl({
  license,
  emailProven,
  email,
  onRotated,
  notice,
  onNotice,
}: RotateAccountKeyControlProps) {
  const t = useTranslations("licenseKeysCard");
  const utils = useQueryClient();
  const { phase, setPhase, error, onRefusal, viewHandlers } = useKeyAction({
    email,
    emailProven,
    onNotice,
    linkSentKey: "linkSent",
  });

  const rotate = useMutation({
    mutationFn: customer.rotateAccountKey,
    onSuccess: (data) => {
      void utils.invalidateQueries(customer.licensesWithCredits());
      setPhase("idle");
      // Not every cloud app confirmed the purge: the old key may still
      // transcribe there until its cached verdict expires.
      onNotice(
        data.cloudCleared
          ? t("rotated")
          : `${t("rotated")} ${t("cloudPurgePending")}`,
      );
      onRotated({ id: data.id, key: data.key });
    },
    onError: (err) => {
      onRefusal(rotateRefusal(err instanceof ApiError ? err.code : undefined));
    },
  });

  return (
    <RotateAccountKeyView
      error={error}
      labels={{
        rotate: t("rotate"),
        confirmTitle: t("confirmTitle"),
        confirmBody: t("confirmBody"),
        confirm: t("confirm"),
        cancel: t("cancel"),
        rotating: t("rotating"),
        verifyTitle: t("verifyTitle"),
        verifyBody: t("verifyBody"),
        sendLink: t("sendLink"),
        sendingLink: t("sendingLink"),
      }}
      licenseId={license.id}
      notice={notice}
      phase={phase}
      {...viewHandlers(
        // The key the user is looking at: if it changed meanwhile, the server
        // answers CONFLICT instead of rotating a key they never saw.
        () => rotate.mutate({ id: license.id, currentKey: license.key }),
        rotate.isPending,
      )}
    />
  );
}

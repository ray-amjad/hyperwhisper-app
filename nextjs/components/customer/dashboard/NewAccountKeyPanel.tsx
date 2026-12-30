import { useEffect, useRef, useState } from "react";
import { useTranslations } from "use-intl";

import { ErrorMessage } from "@/components/ui/ErrorMessage";
import {
  ALERT_OK,
  BTN_PRIMARY_XS,
  BTN_SECONDARY_XS,
  CODE_BOX,
} from "@/components/user/panel-styles";

interface NewAccountKeyPanelProps {
  /** The full key, from the call that made it. Only this page holds it. */
  accountKey: string;
  /** The user says they saved it: the panel, and the key, go away. */
  onDone: () => void;
}

/**
 * The one time a full Account Key is on screen (#2012): right after a rotation
 * or an "Add a new key". It stays until the user says it is saved, and takes
 * the focus, because the button that made the key may be far below it.
 */
export default function NewAccountKeyPanel({
  accountKey,
  onDone,
}: NewAccountKeyPanelProps) {
  const t = useTranslations("licenseKeysCard");
  const panel = useRef<HTMLDivElement>(null);
  const [copy, setCopy] = useState<"idle" | "copied" | "failed">("idle");

  useEffect(() => panel.current?.focus(), []);

  async function copyKey() {
    try {
      await navigator.clipboard.writeText(accountKey);
      setCopy("copied");
    } catch {
      // Insecure context, denied permission or an unfocused document (#872).
      setCopy("failed");
    }
  }

  return (
    <div
      ref={panel}
      aria-label={t("newKeyTitle")}
      className={`mb-4 p-4 outline-none ${ALERT_OK}`}
      role="group"
      tabIndex={-1}
    >
      <p className="text-sm font-medium text-white">{t("newKeyTitle")}</p>
      <p className="mt-1 text-[13px] leading-[1.5] text-[var(--dusk-mute)]">
        {t("newKeyBody")}
      </p>
      {/* dir="ltr": an RTL page must not reverse the segments (#1659). */}
      <code
        className={`mt-3 block select-all break-all rounded-lg ${CODE_BOX} px-3 py-2 font-mono text-sm tracking-[.02em] text-white`}
        dir="ltr"
      >
        {accountKey}
      </code>
      <div className="mt-3 flex flex-wrap gap-2">
        <button
          className={BTN_PRIMARY_XS}
          type="button"
          onClick={() => void copyKey()}
        >
          {copy === "copied" ? t("newKeyCopied") : t("newKeyCopy")}
        </button>
        <button className={BTN_SECONDARY_XS} type="button" onClick={onDone}>
          {t("newKeyDone")}
        </button>
      </div>
      <ErrorMessage aria-live="polite" className="mt-1.5" role="status">
        {copy === "failed" ? t("newKeyCopyFailed") : null}
      </ErrorMessage>
    </div>
  );
}

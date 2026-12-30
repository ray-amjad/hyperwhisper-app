import type { ReactNode } from "react";
import { useTranslations } from "use-intl";

import {
  CARD,
  CHIP,
  CHIP_LAV,
  CHIP_MUTE,
  CODE_BOX,
  LABEL,
} from "@/components/user/panel-styles";

interface License {
  id: string;
  /** The start of the key (`HW-ABCD…`), never the whole key. */
  key: string;
  status: string;
}

interface LicenseKeysCardProps {
  licenses: License[];
  /** Said once under the list: why no key is shown in full. */
  hiddenNote?: string;
  /** Per-key controls under the key's row (rotate and delete). */
  renderActions?: (license: License) => ReactNode;
  /** Above the list: the keys made just now (`NewAccountKeyPanel`). */
  newKeys?: ReactNode;
  /**
   * Account-level controls under the list (the dashboard passes the "Add a
   * new key" control and the line a delete leaves behind).
   */
  footer?: ReactNode;
}

/**
 * License Keys Card
 *
 * Lists the account's keys by their first characters. A full key is shown
 * once, when it is made (#2012). Active keys come first, so an inactive one
 * never sits between two live ones (#1664).
 */
export default function LicenseKeysCard({
  licenses,
  hiddenNote,
  renderActions,
  newKeys,
  footer,
}: LicenseKeysCardProps) {
  const t = useTranslations("accountDashboard");
  // A stable sort: each group keeps the order the server sent.
  const ordered = [...licenses].sort(
    (a, b) => Number(b.status === "granted") - Number(a.status === "granted"),
  );

  return (
    <div className={`${CARD} p-5 sm:p-6`}>
      <p className={`${LABEL} mb-3.5`}>{t("accountKeys")}</p>
      {newKeys}
      <div className="space-y-3">
        {ordered.map((license) => {
          const isActive = license.status === "granted";

          return (
            <div key={license.id}>
              <div className="flex flex-wrap items-center justify-between gap-3">
                {/* dir="ltr": an RTL page must not reverse the segments (#1659). */}
                <code
                  dir="ltr"
                  className={`truncate font-mono text-[var(--dusk-ink)] ${CODE_BOX} px-3 py-1.5 rounded-lg text-sm tracking-[.02em]`}
                >
                  {license.key}
                </code>
                <span
                  className={`${CHIP} shrink-0 ${isActive ? CHIP_LAV : CHIP_MUTE}`}
                >
                  {isActive ? t("active") : t("inactive")}
                </span>
              </div>
              {renderActions ? renderActions(license) : null}
            </div>
          );
        })}
      </div>
      {hiddenNote ? (
        <p className="mt-3 text-xs text-[var(--dusk-mute)]">{hiddenNote}</p>
      ) : null}
      {footer ? <div className="mt-3 border-t border-white/10 pt-1">{footer}</div> : null}
    </div>
  );
}

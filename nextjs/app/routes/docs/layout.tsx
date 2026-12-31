import type { ReactNode } from "react";

import { LocaleLayout } from "~/lib/layout";
import messages from "@/messages/en.json";

import { DocsSidebar } from "@/components/docs/DocsSidebar";
import { defaultLocale } from "@/src/i18n/locales";

export default function DocsLayout({ children }: { children: ReactNode }) {
  return (
    <LocaleLayout locale={defaultLocale} messages={messages}>
      <div className="docs">
        <DocsSidebar />
        <div className="docs-main">{children}</div>
      </div>
    </LocaleLayout>
  );
}

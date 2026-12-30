/**
 * use-intl for a test that calls a component with no `IntlProvider`
 * around it (a hook shim, or a page rendered on its own): the REAL English
 * catalogue through use-intl's own formatter, so an assertion reads what an
 * English visitor sees.
 *
 * Import this before the component is loaded. A test that can wrap its render
 * should use the real provider instead.
 */
import { readFileSync } from "node:fs";

// Bound here, before the mock below replaces the module for later imports.
import { createTranslator } from "use-intl";

import { moduleMock } from "./module-mock";

const messages = JSON.parse(
  readFileSync(new URL("../messages/en.json", import.meta.url), "utf8"),
);

moduleMock.module("use-intl", {
  namedExports: {
    useLocale: () => "en",
    useTranslations: (namespace: string) =>
      createTranslator({ locale: "en", messages, namespace }),
  },
});

import { createElement, type ComponentProps } from "react";
import { MemoryRouter } from "react-router";
import { IntlProvider } from "use-intl";

export function LocaleRender(props: ComponentProps<typeof IntlProvider>) {
  return createElement(
    MemoryRouter,
    { initialEntries: ["/" + props.locale] },
    createElement(IntlProvider, props),
  );
}

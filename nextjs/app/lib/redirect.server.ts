import { creditsMetadata } from "~/routes/marketing/credits-metadata.server";
import { renderToReadableStream } from "react-dom/server";
import { createElement } from "react";
import { loadMessages } from "@/src/i18n/messages";
import { isSupportedLocale } from "@/src/i18n/locales";
import { localizedPageMetadata } from "@/lib/localized-page-metadata";
import { meta, type Metadata } from "./meta";

export const signInMetadata = localizedPageMetadata({
  path: "/user/sign-in",
  title: "Sign In",
});
const titles: Record<string, string> = {
  "user/dashboard": "My Account",
  "user/devices": "Device Activations",
  "user/customers": "Customer Management",
};

// Redirect documents used to carry the source page's head. Keep that
// response for crawlers without changing React Router's data redirects.
export async function redirectDocument(url: URL, response: Response) {
  const [, locale, ...rest] = url.pathname.split("/");
  if (
    !isSupportedLocale(locale) ||
    !response.headers.has("location") ||
    response.status !== 307
  )
    return response;
  const path = rest.join("/");
  const messages = await loadMessages(locale);
  const defaults = messages.metadata as { title: string; description: string };
  let page: Metadata = { title: titles[path] };
  if (path === "credits") page = await creditsMetadata(locale);
  if (path === "checkout")
    page = {
      title: "Checkout",
      description: "Complete your HyperWhisper purchase",
    };
  if (path === "user/sign-in")
    page = await signInMetadata({ params: Promise.resolve({ locale }) });
  const body = await renderToReadableStream(
    createElement("html", null,
      createElement("head", null, ...meta(locale, defaults, page, "redirect")),
      createElement("body"),
    ),
  );
  await body.allReady;
  return new Response(body, response);
}

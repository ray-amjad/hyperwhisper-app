import { docsMarkdownRewrites, docsRedirects } from "@/config/docs.mjs";
import {
  blogLinkRedirects,
  blogPostRedirects,
  localeParam,
} from "@/config/redirects.mjs";

export function redirect(location: string, status = 307) {
  return new Response(null, { status, headers: { location } });
}

function compile(source: string) {
  return new RegExp(
    "^" +
      source
        .replaceAll(".", "\\.")
        .replace(localeParam, localeParam.replace(":locale(", "(?<locale>"))
        .replace("/:path*", "(?:/(?<path>.*))?") +
      "$",
  );
}
function destination(pattern: RegExp, target: string, path: string) {
  const matched = pattern.exec(path);
  if (!matched) return;
  return target
    .replace(":locale", () => matched.groups?.locale ?? "")
    .replace("/:path*", () =>
      matched.groups?.path ? "/" + matched.groups.path : "",
    );
}
const rules = [
  ...blogLinkRedirects,
  ...blogPostRedirects,
  ...docsRedirects,
].map((rule) => ({
  pattern: compile(rule.source),
  target: rule.destination,
  status: "statusCode" in rule ? rule.statusCode : 308,
}));
const markdown = docsMarkdownRewrites.map((rule) => ({
  pattern: compile(rule.source),
  target: rule.destination,
}));

// Configured redirects serialize the parsed query as a key -> values object.
// Locale redirects instead preserve pair order and use form encoding.
function redirectQuery(url: URL) {
  const params = url.searchParams;
  const pairs = Object.keys(Object.fromEntries(params)).flatMap((key) =>
    params.getAll(key).map((value) =>
      encodeURIComponent(key) + "=" + encodeURIComponent(value)
    ),
  );
  return pairs.length ? "?" + pairs.join("&") : "";
}

export function configuredRedirect(url: URL) {
  const path = url.pathname;
  if (path.includes("//"))
    return redirect(path.replace(/\/{2,}/g, "/") + redirectQuery(url), 308);
  if (path !== "/" && !path.startsWith("/api/") && path.endsWith("/"))
    return redirect(path.slice(0, -1) + redirectQuery(url), 308);
  for (const { pattern, target, status } of rules) {
    const to = destination(pattern, target, path);
    if (to) {
      const [base, hash] = to.split("#");
      return redirect(base + redirectQuery(url) + (hash ? "#" + hash : ""), status);
    }
  }
}

export function rewriteRequest(request: Request) {
  const url = new URL(request.url);
  // The retired checkout handler forwards its query verbatim. The old Worker
  // grouped repeated keys and encoded spaces as + before calling it.
  if (url.pathname === "/api/checkout" && url.search) {
    const params = new URLSearchParams(url.search);
    url.search = "";
    for (const key of new Set(params.keys())) {
      for (const value of params.getAll(key))
        url.searchParams.append(key, value);
    }
    return new Request(url, request);
  }
  for (const rule of markdown) {
    const to = destination(rule.pattern, rule.target, url.pathname);
    if (to) {
      url.pathname = to;
      return new Request(url, request);
    }
  }
  return request;
}

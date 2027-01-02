#!/usr/bin/env node
// @ts-check
/**
 * Records what a build of the site answers, so two builds can be compared
 * (scripts/site-parity/diff.mjs). Used to move the site off Next.js without
 * changing an address, a redirect, a header, a meta tag or an API answer.
 *
 *   node scripts/site-parity/record.mjs http://localhost:8787 out.json [--live] [--only TEXT]
 *
 * --live sends only GETs with no credentials: safe against the real site.
 */
import { createHash, createHmac } from "node:crypto";
import { writeFileSync } from "node:fs";

import { docsRedirects } from "../../config/docs.mjs";
import { blogLinkRedirects, blogPostRedirects, localeParam } from "../../config/redirects.mjs";
import { localeCodes } from "../../src/i18n/locale-codes.mjs";

const [origin, out, ...flags] = process.argv.slice(2);
const live = flags.includes("--live");
const only = flags.includes("--only") ? flags[flags.indexOf("--only") + 1] : "";
const BASE = new URL(origin).origin;

/** @typedef {{ id?: string, method?: string, path: string, headers?: Record<string,string>, body?: string, local?: boolean }} Case */
/** @type {Case[]} */
const cases = [];
const get = (/** @type {string} */ path, /** @type {Record<string,string>} */ headers = {}, id = "") =>
  cases.push({ path, headers, id });

const LOCALIZED = ["", "/download", "/support", "/credits", "/open-source", "/linux", "/older-versions",
  "/legal/privacy-policy", "/legal/terms-of-service", "/legal/refund-policy", "/checkout", "/customer",
  "/customer/dashboard", "/customer/sign-in", "/manage-billing", "/purchase-success", "/user", "/user/sign-in",
  "/user/dashboard", "/user/customers", "/user/devices", "/user/auth/sign-out", "/blog", "/latency",
  "/choosing-a-model", "/pricing", "/docs", "/docs/models", "/legal/privacy", "/legal", "/zzz", "/user/zzz", "/blog/zzz"];
for (const locale of localeCodes) for (const path of LOCALIZED) get(`/${locale}${path}`);

for (const path of LOCALIZED) if (path) get(path);
for (const lang of ["de-DE,de;q=0.9,en;q=0.8", "zh-TW,zh;q=0.9", "zh-CN", "pt-BR,pt;q=0.9", "nb-NO,no;q=0.8", "xx", "*", ""])
  for (const path of ["/", "/download", "/latency", "/zzz"]) get(path, { "accept-language": lang }, `lang=${lang}`);
for (const path of ["/", "/support", "/de/support", "/en/blog", "/blog", "/en/latency"]) {
  get(path, { cookie: "NEXT_LOCALE=fr" }, "cookie=fr");
  get(path, { cookie: "NEXT_LOCALE=fr", "accept-language": "de" }, "cookie=fr,lang=de");
  get(path, { cookie: "NEXT_LOCALE=zzz" }, "cookie=bad");
}
for (const path of ["/", "/en", "/en/support", "/en/pricing", "/download", "/en/user/dashboard", "/en/blog", "/en/credits",
  "/en/user/sign-in", "/docs/models", "/blog", "/api/config", "/en/purchase-success", "/en/checkout", "/api/checkout"])
  get(`${path}?utm_source=x&a=1&a=2&b=%20%2F`, {}, "query");
for (const path of ["/en/", "/en//", "//en", "/en/support/", "/EN", "/En/support", "/docs/", "/docs/models/", "/blog/", "/latency/", "/api/config/",
  "/en/user/", "/docsx", "/apix", "/modelsx", "/models/", "/models/x", "/en/users", "/en/user-guide", "/en/docsx", "/zh-hant", "/zh-Hant/support",
  "/%", "/%ff", "/en/%E0%A4%A", "/en/%zz", "/x.png", "/.env", "/en/x.png", "/en/support.html", "/wp-login.php", "/en/blog/x.y",
  "/api", "/api/zzz", "/api/license", "/_next/zzz", "/_next/static/zzz.js", "/index", "/en/index", "/favicon.ico", "/robots.txt", "/sitemap.xml",
  "/docs/sitemap.xml", "/docs/llms.txt", "/docs/llms-full.txt", "/docs.md", "/docs-md", "/docs-md/models", "/docs/zzz", "/docs/zzz.md", "/docs/index",
  "/docs/index.md", "/docs/model-management", "/docs/api-reference", "/docs/api-reference/local-api", "/docs/windows", "/appcast.xml", "/appcast-windows.xml",
  "/linux-latest.json", "/og-image.png", "/icon/32.png", "/icon/256.png", "/apple-touch-icon.png", "/models", "/api/config", "/api/internal/models",
  "/en/blog/good-dictation-software", "/en/blog/dictation-mac-not-working", "/en/blog/medical-voice-recognition-software", "/de/blog/best-dictation-software",
  "/api/download", "/api/download?platform=mac", "/api/download?platform=windows", "/api/download?platform=windows&arch=arm64", "/api/download?platform=linux",
  "/api/geo/nearest-region", "/api/geo/nearest-region?regions=iad,lhr", "/en/credits?license_key=x", "/en/credits?email=a&email=b", "/en/purchase-success?type=credits",
  "/en/purchase-success?checkout_id=x", "/en/user/sign-in?returnTo=/en/user/dashboard", "/en/user/sign-in?error=INVALID_TOKEN", "/en/customer?x=1",
  "/en/latency?_rsc=abc", "/en/support?_rsc=abc"])
  get(path);

// Everything the sitemaps list, and the Markdown twin of every docs page.
for (const map of ["/sitemap.xml", "/docs/sitemap.xml"]) {
  const xml = await (await fetch(BASE + map)).text();
  for (const [, loc] of xml.matchAll(/<loc>([^<]+)<\/loc>/g)) {
    const { pathname } = new URL(loc);
    get(pathname);
    if (pathname.startsWith("/docs")) get(`${pathname}.md`);
  }
}
// Vary one segment at a time so a case-insensitive parent cannot hide a
// case-insensitive child. Include dynamic articles and every configured rule.
const sources = [...docsRedirects, ...blogPostRedirects, ...blogLinkRedirects]
  .flatMap(({ source }) => source.includes(localeParam)
    ? localeCodes.map((locale) => source.replace(localeParam, locale))
    : [source])
  .flatMap((path) => path.endsWith("/:path*")
    ? ["", "/models", "/api-reference/local-api"].map((tail) => path.replace("/:path*", tail))
    : [path]);
const pages = cases.map(({ path }) => path).filter((path) =>
  /^\/(?:en|de|docs)(?:\/|$)/.test(path) && !/[?.%]/.test(path));
for (const path of new Set([...pages, ...sources])) {
  const parts = path.split("/");
  for (const [i, part] of parts.entries()) {
    if (!part || (i === 1 && part !== "docs")) continue;
    get(parts.with(i, part.replace(/[a-z]/, (letter) => letter.toUpperCase())).join("/"));
  }
}
for (const locale of localeCodes) get('/' + locale.toUpperCase() + '/support');
for (const path of ["/en/DOWNLOAD", "/en/PRICING", "/EN/pricing", "/docs/Windows", "/docs/Models.md", "/docs/models.MD"]) get(path);

// Escape one segment at a time. Static page names are matched literally,
// while a dynamic blog slug still reaches the article loader decoded.
for (const path of new Set(cases.map(({ path }) => path))) {
  if (/[?.%]/.test(path) || !/^\/(?:docs|[a-z]{2}(?:-Hant)?)\//.test(path)) continue;
  const parts = path.split("/");
  if (parts[1] !== "docs" && !LOCALIZED.includes("/" + parts.slice(2).join("/"))) continue;
  for (let i = 2; i < parts.length; i++) {
    const part = parts[i];
    if (!/^[a-z]/.test(part)) continue;
    get(parts.with(i, "%" + part.charCodeAt(0).toString(16) + part.slice(1)).join("/"));
  }
}
for (const path of ["/en/supp%6Frt", "/%65n/support", "/%73upport", "/%64ocs/models",
  "/docs/%6dodels.md", "/docs/%69ndex.md", "/docs/windows%2Ffaq.md",
  "/en/blog/%2Fvideo-transcription-software", "/en/blog/video-transcription-software%2F",
  "/api/%6eope", "/models/%6eope", "/de/%73upport.html",
  "/docs/api-reference/server-%2B-provider-snapshot", "/en/blog/%76ideo-transcription-software"])
  get(path);

const complexQuery = "from=abc&b=1&from=x&space=a+b&plus=%2B&none&empty=&escaped=%2f%25%3D&utf=%C3%A9&sp%20ace=x%20y&b=2&punct=~!*()";
for (const path of new Set([...sources, "/", "/support", "/EN/pricing", "/zh-hant/support",
  "/latency", "/blog/post", "/en/support/", "/docs/models/", "/en//support", "/api/checkout",
  "/en/customer", "/en/customer/dashboard", "/en/customer/sign-in", "/en/manage-billing",
  "/en/user", "/en/user/dashboard", "/en/user/devices", "/en/user/customers", "/en/checkout"]))
  get(path + "?" + complexQuery);
for (const path of ["/en", "/de/support", "/sitemap.xml", "/robots.txt", "/appcast.xml", "/api/config", "/docs/models", "/zzz", "/en/zzz", "/api/license/validate"])
  cases.push({ method: "HEAD", path });

const KEY = "PARITY-KEY-0001-AAAA-BBBB";
if (!live) {
  const json = { "content-type": "application/json" };
  const internal = { ...json, "x-internal-secret": "parity-internal" };
  const API = ["/api/account/activate", "/api/account/credits", "/api/account/deactivate", "/api/account/validate", "/api/auth/get-session", "/api/auth/zzz",
    "/api/checkout/credits", "/api/checkout", "/api/config", "/api/customer/profile", "/api/download", "/api/geo/nearest-region",
    "/api/internal/account-keys/fingerprints", "/api/internal/grant-license", "/api/internal/granted-emails", "/api/internal/latency/prune", "/api/internal/latency",
    "/api/internal/licenses-for-email", "/api/internal/models", "/api/internal/sessions/prune", "/api/license/activate", "/api/license/credits", "/api/license/deactivate",
    "/api/license/validate", "/api/mcp/admin", "/api/webhooks/add-blog-post", "/api/webhooks/stripe", "/docs-md/models", "/docs/llms.txt", "/models",
    "/en/user/auth/sign-out", "/en/support", "/sitemap.xml", "/robots.txt", "/en/zzz"];
  for (const path of API) for (const method of ["GET", "OPTIONS", "PUT", "DELETE", "PATCH"]) cases.push({ method, path, id: "method" });
  const bodies = { empty: "", bad: "{", array: "[]", nokey: "{}", number: '{"license_key":5}', unknown: '{"license_key":"NOPE-NOPE-NOPE"}', nul: '{"license_key":"a\\u0000b"}',
    good: JSON.stringify({ license_key: KEY }), credits: JSON.stringify({ license_key: ` ${KEY} `, include_credits: true, device_id: "d1", device_name: "Mac" }),
    probe: JSON.stringify({ license_key: KEY, probe_only: true }), revoked: JSON.stringify({ license_key: "PARITY-KEY-0002-CCCC-DDDD" }),
    deduct: JSON.stringify({ license_key: KEY, amount: 1.5 }), badamount: JSON.stringify({ license_key: KEY, amount: -1 }),
    device: JSON.stringify({ license_key: KEY, device_id: "d1" }), huge: JSON.stringify({ license_key: "x".repeat(20000) }) };
  let ip = 1;
  // The credits charge answers only a call with the internal secret.
  const charges = ["/api/account/credits", "/api/license/credits"];
  for (const path of API) for (const [id, body] of Object.entries(bodies))
    cases.push({ method: "POST", path, id, body, headers: { ...(charges.includes(path) ? internal : json), "cf-connecting-ip": `10.0.${ip >> 8}.${ip++ & 255}`, "x-forwarded-for": `10.1.0.${ip & 255}` } });
  const temporary = "HW-PARITY-TEMPORARY";
  for (const prefix of ["/api/license", "/api/account"]) {
    const credits = prefix + "/credits";
    get(credits, { authorization: `bEaReR   ${KEY.toLowerCase()}` }, "typed bearer");
    get(credits + "?license_key=unknown", { authorization: `Bearer ${KEY}` }, "header wins");
    get(credits + "?license_key=" + KEY, { authorization: "Bearer unknown" }, "unknown header wins");
    get(credits + "?license_key=" + KEY, { authorization: "Basic ignored" }, "query fallback");
    get(credits, { authorization: `Bearer ${temporary}` }, "temporary key");
    for (const license_key of [KEY.toLowerCase(), temporary, temporary.toLowerCase()])
      cases.push({ method: "POST", path: prefix + "/validate", headers: internal,
        body: JSON.stringify({ license_key, include_credits: true }), id: "spelling " + license_key });
    cases.push({ method: "POST", path: credits, headers: internal,
      body: JSON.stringify({ license_key: temporary, amount: 1 }), id: "temporary debit" });
  }
  cases.push({ method: "POST", path: "/api/checkout/credits", headers: json,
    body: JSON.stringify({ amount: 10, licenseKey: temporary }), id: "temporary top-up" });
  for (const route of ["grant-license", "licenses-for-email", "granted-emails"]) {
    const path = "/api/internal/" + route;
    cases.push({ method: "HEAD", path, headers: internal, id: "removed" });
    cases.push({ method: "POST", path, headers: internal, id: "removed", body: '{"email":"user@parity.test"}' });
    get(path + "/", internal, "removed");
  }
  get(`/api/license/credits?license_key=${KEY}`, {}, "query key");
  get("/api/license/credits", { authorization: `Bearer ${KEY}` }, "bearer key");
  get("/api/account/credits", { authorization: "Bearer nope" }, "bad bearer");
  for (const [path, body] of /** @type {[string,string][]} */ ([
    ["/api/internal/licenses-for-email", '{"email":"user@parity.test"}'], ["/api/internal/licenses-for-email", "{}"],
    ["/api/internal/granted-emails", "{}"], ["/api/internal/grant-license", "{}"], ["/api/internal/latency", '{"samples":[]}'],
    ["/api/internal/latency", '{"samples":[{"provider":"groq","flyRegion":"iad","latencyMs":5,"attempt":1,"ok":true,"audioSeconds":4},{"provider":"zz"}]}'],
    ["/api/license/validate", bodies.credits]])) cases.push({ method: "POST", path, body, headers: internal, id: `internal ${body.slice(0, 30)}` });
  for (const path of ["/api/internal/granted-emails", "/api/internal/models", "/api/internal/licenses-for-email?email=user@parity.test"]) get(path, internal, "internal");
  for (const path of ["/api/internal/latency/prune", "/api/internal/sessions/prune", "/api/internal/account-keys/fingerprints"]) get(path, { authorization: "Bearer parity-cron" }, "cron");
  const mcp = { ...json, authorization: "Bearer parity-mcp-parity-mcp-parity-mcp-0" };
  for (const body of ['{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"p","version":"1"}}}',
    '{"jsonrpc":"2.0","id":2,"method":"tools/list"}', '{"jsonrpc":"2.0","method":"notifications/initialized"}', "[]", "{", '{"jsonrpc":"2.0","id":3,"method":"zzz"}'])
    cases.push({ method: "POST", path: "/api/mcp/admin", body, headers: mcp, id: body.slice(0, 50) });
  cases.push({ method: "GET", path: "/api/mcp/admin", headers: mcp, id: "authorized" });
  for (const name of ["create_temporary_key", "revoke_temporary_key"]) {
    cases.push({ method: "POST", path: "/api/mcp/admin", headers: mcp, id: name,
      body: JSON.stringify({ jsonrpc: "2.0", id: 4, method: "tools/call", params: { name, arguments: {} } }) });
  }
  const event = JSON.stringify({ id: "evt_parity", object: "event", type: "customer.created", api_version: "2024-06-20", created: 1, data: { object: { id: "cus_x", object: "customer" } } });
  const stamp = Math.floor(Date.now() / 1000);
  const signature = createHmac("sha256", "whsec_parity").update(`${stamp}.${event}`).digest("hex");
  cases.push({ method: "POST", path: "/api/webhooks/stripe", body: event, headers: { ...json, "stripe-signature": `t=${stamp},v1=${signature}` }, id: "signed" });
  cases.push({ method: "POST", path: "/api/webhooks/stripe", body: event, headers: { ...json, "stripe-signature": `t=${stamp},v1=00` }, id: "bad signature" });
  for (const type of ["checkout.session.completed", "checkout.session.async_payment_succeeded"]) {
    const body = JSON.stringify({ id: "evt_review_" + type, object: "event", type,
      data: { object: { id: "cs_review", payment_status: "paid", amount_total: 530, currency: "usd",
        metadata: { purchase_type: "credits", credit_amount: "5000", license_key: "PARITY-…",
          account_key_id: "00000000-0000-4000-8000-0000000000a2" } } } });
    const sig = createHmac("sha256", "whsec_parity").update(`${stamp}.${body}`).digest("hex");
    cases.push({ method: "POST", path: "/api/webhooks/stripe", body,
      headers: { ...json, "stripe-signature": `t=${stamp},v1=${sig}` }, id: "held " + type });
  }
  const outrank = { ...json, authorization: "Bearer parity-outrank" };
  for (const body of ["{}", '{"event_type":"publish_articles","data":{"articles":[]}}', '{"event_type":"publish_articles","data":{"articles":[{"id":"9"}]}}',
    '{"event_type":"publish_articles","data":{"articles":[{"id":"parity-9","title":"Hooked","slug":"hooked","content_markdown":"x","content_html":"<p>x</p>","meta_description":"d","created_at":"2026-10-01T00:00:00Z","tags":["mac"]}]}}'])
    cases.push({ method: "POST", path: "/api/webhooks/add-blog-post", body, headers: outrank, id: body.slice(0, 80) });
  const cookie = (/** @type {string} */ token) => {
    const sig = createHmac("sha256", "parity-parity-parity-parity-parity-0").update(token).digest("base64");
    return `better-auth.session_token=${encodeURIComponent(`${token}.${sig}`)}`;
  };
  const as = { user: cookie("parity-user-token-000000000000000"), admin: cookie("parity-admin-token-00000000000000"), stale: cookie("gone-gone-gone-gone-gone-gone-000") };
  for (const locale of ["en", "de", "ar"]) {
    for (const query of [
      "license_key=" + temporary, "id=+" + temporary.toLowerCase(), "id=x&license_key=Hw-unknown",
      "license_key=x&license_key=%09hw-other", "account=unknown", "account=x&account=unknown",
      "account=00000000-0000-4000-8000-0000000000a1", "account=00000000-0000-4000-8000-0000000000a3",
    ]) {
      const path = `/${locale}/credits?${query}`;
      get(path, {}, "signed out");
      get(path, { cookie: as.user }, "signed in");
    }
  }
  // The HTTP suite exercises the portal procedures separately through its transport adapter.
  for (const [who, value] of Object.entries(as)) {
    for (const path of ["/en/user", "/en/user/dashboard", "/de/user/dashboard", "/en/user/sign-in", "/en/user/sign-in?returnTo=/en/user/devices", "/en/user/sign-in?returnTo=https://evil.test/",
      "/en/user/sign-in?returnTo=/en/user/sign-in", "/en/user/customers", "/en/user/devices", "/en/customer", "/en/customer/sign-in", "/en/customer/dashboard", "/en/manage-billing",
      "/en/credits", "/api/auth/get-session"]) get(path, { cookie: value }, `as ${who}`);
  }
  for (const target of ["/en/support?" + complexQuery, "/docs/models?name=a+b#models", "/en/pricing?" + complexQuery])
    get("/en/user/sign-in?" + new URLSearchParams({ returnTo: target }), { cookie: as.user }, "as user");
  const callbackURL = "/en/user/dashboard";
  const errorCallbackURL = `/en/user/sign-in?${new URLSearchParams({ returnTo: callbackURL })}`;
  cases.push({ method: "POST", path: "/api/auth/sign-in/magic-link",
    body: JSON.stringify({ email: "new@parity.test", callbackURL, errorCallbackURL }),
    headers: { ...json, origin: BASE }, id: "magic link" });
  cases.push({ method: "POST", path: "/api/auth/sign-in/magic-link", body: '{"email":"x"}', headers: { ...json, origin: BASE }, id: "bad email" });
  cases.push({ method: "POST", path: "/api/auth/sign-in/magic-link", body: '{"email":"new@parity.test"}', headers: { ...json, origin: "https://evil.test", cookie: "a=b" }, id: "bad origin" });
  get(`/api/auth/magic-link/verify?${new URLSearchParams({ token: "nope", callbackURL, errorCallbackURL })}`, {}, "bad token");
  cases.push({ method: "POST", path: "/en/user/auth/sign-out", headers: { cookie: as.user, origin: BASE }, id: "as user" });
  get("/en/user/dashboard", { cookie: as.user }, "after sign-out");
}

const ENTITIES = /** @type {Record<string,string>} */ ({ amp: "&", lt: "<", gt: ">", quot: '"', "#x27": "'", "#39": "'", nbsp: "\u00a0" });
const decode = (/** @type {string} */ text) => text.replace(/&(#?\w+);/g, (all, name) => ENTITIES[name] ?? (/^#x/i.test(name) ? String.fromCodePoint(parseInt(name.slice(2), 16)) : /^#/.test(name) ? String.fromCodePoint(Number(name.slice(1))) : all));
const squash = (/** @type {string} */ text) => decode(text).replace(/\s+/g, " ").trim();
const strip = (/** @type {string} */ text) => text.replaceAll(BASE, "ORIGIN").replaceAll(encodeURIComponent(BASE), "ORIGIN");
const hash = (/** @type {string|Buffer} */ data) => createHash("sha256").update(data).digest("hex").slice(0, 16);
/** @param {string} tag */
const attrs = (tag) => Object.fromEntries([...tag.matchAll(/\s([\w:-]+)(?:="([^"]*)")?/g)].map(([, k, v]) => [k.toLowerCase(), decode(v ?? "")]));

/** @param {string} html */
export function describeHtml(html) {
  const jsonLd = [...html.matchAll(/<script[^>]*application\/ld\+json[^>]*>([\s\S]*?)<\/script>/g)].map((m) => { try { return JSON.parse(m[1]); } catch { return m[1]; } });
  const clean = html.replace(/<!--[\s\S]*?-->/g, "").replace(/<(script|style|noscript)\b[\s\S]*?<\/\1>/g, "");
  const [head = "", body = ""] = clean.split(/<body[^>]*>/);
  const metas = [...clean.matchAll(/<meta\b[^>]*>/g)].map((m) => attrs(m[0])).map((a) => `${a.name ?? a.property ?? a["http-equiv"] ?? "charset"}${a.media ? `[${a.media}]` : ""}=${a.content ?? a.charset}`).sort();
  const links = [...clean.matchAll(/<link\b[^>]*>/g)].map((m) => attrs(m[0])).filter((a) => !/preload|stylesheet|modulepreload|preconnect|prefetch|expect/.test(a.rel ?? ""))
    .map((a) => [a.rel, a.hreflang, a.type, a.sizes, a.title, a.href].filter(Boolean).join(" ")).sort();
  const htmlTag = attrs(/<html\b[^>]*>/.exec(html)?.[0] ?? "");
  const flow = [...body.matchAll(/<(a|img|h[1-6]|form|input|button|iframe|video|source|select|option|label|main|nav|footer|header|svg)\b[^>]*>/g)].map((m) => {
    const a = attrs(m[0]);
    return [m[1], a.href, a.src, a.alt, a.action, a.type, a.name, a.placeholder, a.rel, a.target, a["aria-label"], a.role].filter((v) => v !== undefined).join("|");
  });
  return {
    title: [...clean.matchAll(/<title[^>]*>([\s\S]*?)<\/title>/g)].filter((m) => (m.index ?? 0) < head.length + 4000).map((m) => squash(m[1]))[0], lang: htmlTag.lang, dir: htmlTag.dir, metas, links, jsonLd,
    text: squash(body.replace(/<svg\b[\s\S]*?<\/svg>/g, " ").replace(/<\/?(?:b|i|em|strong|a|span|code)\b[^>]*>/g, "").replace(/<[^>]+>/g, " ")), flow,
    classes: hash([...body.matchAll(/class="([^"]*)"/g)].map((m) => m[1]).join("\n")),
  };
}

const KEEP = ["location", "content-type", "cache-control", "set-cookie", "link", "allow", "retry-after", "www-authenticate", "x-robots-tag", "vary",
  "content-security-policy", "x-frame-options", "x-content-type-options", "referrer-policy", "permissions-policy", "access-control-allow-origin", "access-control-allow-methods", "content-disposition"];
/** @param {Case} c */
async function record(c) {
  /** @type {Record<string, unknown>} */
  const row = {};
  // A raw path: `new URL` would fold `//en` and dot segments.
  const res = await fetch(BASE + c.path, { method: c.method ?? "GET", redirect: "manual", body: c.body || undefined,
    headers: { "accept-language": "en", "user-agent": "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) Chrome/140 Safari/537.36", accept: "text/html,*/*", ...c.headers } });
  row.status = res.status;
  for (const name of KEEP) {
    const value = name === "set-cookie" ? res.headers.getSetCookie().join("\n") : res.headers.get(name);
    if (value) row[name] = strip(value);
  }
  const data = Buffer.from(await res.arrayBuffer());
  const type = res.headers.get("content-type") ?? "";
  if (/text\/html/.test(type)) row.html = JSON.parse(strip(JSON.stringify(describeHtml(data.toString()))));
  else if (/json|text|xml|markdown/.test(type) || data.length < 2000) {
    const text = strip(data.toString());
    row.body = text.length > 20000 ? `${text.length} ${hash(text)}` : text;
  } else row.body = `${data.length} ${hash(data)}`;
  return row;
}

/** @type {Record<string, unknown>} */
const results = {};
const seen = new Set();
const todo = cases.filter((c) => !only || c.path.includes(only)).map((c) => ({ c, key: `${c.method ?? "GET"} ${c.path}${c.id ? ` (${c.id})` : ""}` }))
  .filter(({ key }) => !seen.has(key) && seen.add(key));
const safe = todo.filter(({ c }) => (c.method ?? "GET") === "GET" && !c.id && !c.path.startsWith("/api"));
const ordered = todo.filter((t) => !safe.includes(t));
let done = 0;
const run = async (/** @type {typeof todo[number]} */ { c, key }) => {
  try { results[key] = await record(c); } catch (error) { results[key] = { failed: String(error instanceof Error ? error.cause ?? error : error) }; }
  if (++done % 200 === 0) console.error(`${done}/${todo.length}`);
};
const queue = [...safe];
await Promise.all(Array.from({ length: live ? 4 : 6 }, async () => { for (let t = queue.shift(); t; t = queue.shift()) await run(t); }));
for (const t of ordered) await run(t); // writes and credentialed reads, one at a time, in order
writeFileSync(out, JSON.stringify(Object.fromEntries(todo.map(({ key }) => [key, results[key]])), null, 1));
console.error(`${done} requests -> ${out}`);

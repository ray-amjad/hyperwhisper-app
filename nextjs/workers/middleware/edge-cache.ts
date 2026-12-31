import { SITE_URL } from "@/lib/site-metadata";
import { isSupportedLocale } from "@/src/i18n/locales";
import { hasSession } from "./i18n";

declare const __BUILD_ID__: string;
const YEAR = 31536000;
const DAY = 86400;
export { PRIVATE } from "@/lib/cache-control";

// Opt in only pages whose complete output depends on the path alone.
function lifetime(path: string) {
  if (path.endsWith(".data")) return;
  if (
    /^\/docs(?:-md)?(?:\/[^.]+)?$/.test(path) ||
    /^\/docs\/llms(?:-full)?\.txt$/.test(path) ||
    path === "/docs/sitemap.xml" ||
    path === "/robots.txt"
  )
    return YEAR;
  if (isSupportedLocale(path.slice(1))) return YEAR;
  const [, locale, ...parts] = path.split("/");
  if (
    isSupportedLocale(locale) &&
    /^(download|support|older-versions|linux|open-source|purchase-success|legal\/(privacy-policy|terms-of-service|refund-policy))$/.test(
      parts.join("/"),
    )
  )
    return YEAR;
  if (/^\/en\/blog(?:\/[^/]+)?$/.test(path) || path === "/sitemap.xml")
    return 60;
  if (/^\/en\/(latency|choosing-a-model)$/.test(path)) return 3600;
}
function key(url: URL) {
  // Publication POSTs can arrive on the bare domain even though GETs redirect.
  const origin =
    url.hostname === "hyperwhisper.com" ||
    url.hostname === "www.hyperwhisper.com"
      ? SITE_URL
      : url.origin;

  return new Request(origin + url.pathname + "?build=" + __BUILD_ID__);
}

// The webhook can evict this location's copies. Other locations refresh
// blog pages and the sitemap after 60 seconds.
export async function expirePage(url: URL) {
  try {
    return await (caches as CacheStorage & { default: Cache }).default.delete(key(url));
  } catch {
    // Publishing already succeeded. The normal 60-second refresh still applies.
    return false;
  }
}

const refreshing = new Set<string>();
export async function edgeCache(
  request: Request,
  ctx: ExecutionContext,
  render: () => Promise<Response>,
) {
  const url = new URL(request.url);
  const ttl = lifetime(url.pathname) ?? 0;
  if (!ttl) return render();
  const control = ["/sitemap.xml", "/docs/sitemap.xml", "/robots.txt"].includes(
    url.pathname,
  )
    ? "public, max-age=0, must-revalidate"
    : ttl === YEAR
      ? "s-maxage=31536000"
      : `s-maxage=${ttl}, stale-while-revalidate=${ttl === 3600 ? 2592000 : YEAR - ttl}`;
  const eligible =
    request.method === "GET" &&
    !request.headers.has("authorization") &&
    !hasSession(request.headers) &&
    // Publication only evicts the literal article URL.
    !(url.pathname.startsWith("/en/blog/") && url.pathname.includes("%")) &&
    !url.search;
  const cacheKey = key(url);
  const cache = eligible
    ? (globalThis.caches as CacheStorage & { default?: Cache } | undefined)?.default
    : undefined;
  async function fresh(background = false) {
    const res = await render();
    if (res.status !== 200 || res.headers.has("set-cookie")) return res;
    const response = new Response(res.body, res);
    response.headers.set("Cache-Control", control);
    if (cache) {
      const copy = background ? response : response.clone();
      copy.headers.set("Cache-Control", `public, max-age=${ttl + DAY}`);
      copy.headers.set("X-Rendered-At", String(Date.now()));
      const save = cache.put(cacheKey, copy).catch(() => undefined);
      if (background) await save;
      else ctx.waitUntil(save);
    }
    return response;
  }
  if (!cache) return fresh();
  // An unavailable edge cache must not take the origin down with it.
  const hit = await cache.match(cacheKey).catch(() => undefined);
  if (!hit) return fresh();
  const age = (Date.now() - Number(hit.headers.get("X-Rendered-At"))) / 1000;
  if (age >= ttl + DAY) return fresh();
  if (age >= ttl && !refreshing.has(cacheKey.url)) {
    refreshing.add(cacheKey.url);
    ctx.waitUntil(fresh(true).finally(() => refreshing.delete(cacheKey.url)));
  }
  const response = new Response(hit.body, hit);
  response.headers.delete("X-Rendered-At");
  response.headers.set("Cache-Control", control);
  return response;
}

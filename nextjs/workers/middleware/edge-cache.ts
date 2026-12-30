import { PRIVATE } from "@/lib/cache-control";
import { SITE_URL } from "@/lib/site-metadata";
import { isSupportedLocale } from "@/src/i18n/locales";

declare const __BUILD_ID__: string;
const TTL = 60;
// Only the Worker gets a fresh minute. A downstream cache must revalidate hits.
const PUBLIC = "public, max-age=0, must-revalidate";

export { PRIVATE };

// Opt in only pages whose complete output depends on the path alone.
function publicPage(path: string) {
  if (path.endsWith(".data")) return false;
  if (
    /^\/docs(?:-md)?(?:\/[^.]+)?$/.test(path) ||
    /^\/docs\/llms(?:-full)?\.txt$/.test(path) ||
    path === "/docs/sitemap.xml" ||
    path === "/robots.txt" ||
    path === "/sitemap.xml" ||
    /^\/en\/(latency|choosing-a-model)$/.test(path) ||
    // Publication only evicts the literal article URL.
    /^\/en\/blog(?:\/[^/%]+)?$/.test(path)
  )
    return true;
  if (isSupportedLocale(path.slice(1))) return true;
  const [, locale, ...parts] = path.split("/");

  return (
    isSupportedLocale(locale) &&
    /^(download|support|older-versions|linux|open-source|purchase-success|legal\/(privacy-policy|terms-of-service|refund-policy))$/.test(
      parts.join("/"),
    )
  );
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
    return await (caches as CacheStorage & { default: Cache }).default.delete(
      key(url),
    );
  } catch {
    // Publishing already succeeded. The normal 60-second refresh still applies.
    return false;
  }
}

function pageResponse(result: Response, control: string) {
  const response = new Response(result.body, result);

  response.headers.delete("X-Rendered-At");
  response.headers.set("Cache-Control", control);

  return response;
}

export async function edgeCache(
  request: Request,
  ctx: ExecutionContext,
  render: () => Promise<Response>,
) {
  const url = new URL(request.url);
  const eligible =
    request.method === "GET" &&
    !request.headers.has("authorization") &&
    !request.headers.has("cookie") &&
    !url.search &&
    publicPage(url.pathname);

  if (!eligible) return pageResponse(await render(), PRIVATE);

  const cache = (
    globalThis.caches as (CacheStorage & { default?: Cache }) | undefined
  )?.default;
  const cacheKey = key(url);
  // An unavailable edge cache must not take the origin down with it.
  const hit = await cache?.match(cacheKey).catch(() => undefined);

  if (hit) {
    const age = Date.now() - Number(hit.headers.get("X-Rendered-At") ?? NaN);

    if (age >= 0 && age < TTL * 1000) return pageResponse(hit, PUBLIC);
  }

  const renderedAt = Date.now();
  const result = await render();
  const { headers } = result;

  if (
    result.status !== 200 ||
    headers.has("set-cookie") ||
    headers.has("vary") ||
    /\b(private|no-store|no-cache)\b/i.test(headers.get("cache-control") ?? "")
  )
    return pageResponse(result, PRIVATE);

  const response = pageResponse(result, PUBLIC);

  if (cache) {
    const copy = response.clone();

    copy.headers.set("Cache-Control", `public, max-age=${TTL}`);
    copy.headers.set("X-Rendered-At", String(renderedAt));
    ctx.waitUntil(cache.put(cacheKey, copy).catch(() => undefined));
  }

  return response;
}

import { expirePage } from "@/workers/middleware/edge-cache";
import { z } from "zod";
import { createHmac, timingSafeEqual } from "node:crypto";
import { and, eq, ne } from "drizzle-orm";
import { timingSafeEqualSecret } from "@/lib/security/timing-safe-secret";
import { env } from "@/src/env/server.mjs";
import { db } from "@/src/db";
import { blogPosts } from "@/src/db/schema/blog-posts";
import { sanitizeBlogHtml } from "@/src/content/sanitize-blog-html";
import {
  declaresLengthOver,
  payloadTooLarge,
  readBoundedText,
} from "@/src/lib/bounded-body";

/**
 * Outrank "publish_articles" webhook.
 *
 * Auth (issue #842): Outrank itself can only authenticate with a static
 * `Authorization: Bearer <OUTRANK_WEBHOOK_TOKEN>` — its webhook spec has no
 * request signing, so it never sends a signature header. The bearer token is
 * therefore the operative, permanent auth and must be treated as a long-lived
 * shared secret: keep it secret and rotate it if it may have leaked.
 *
 * The optional HMAC path (OUTRANK_WEBHOOK_SIGNING_SECRET) only engages when a
 * signing-capable proxy sits in front of this endpoint and sends a signature
 * header. When that secret is unset (the expected state for direct Outrank
 * deliveries) the bearer token is the sole auth — the HMAC branch is then
 * intentionally inert, not dead code, and exists so an integrity-binding proxy
 * can be added later without a code change.
 *
 * Upserts each article into blog_posts (keyed on external_id) and revalidates
 * the blog routes so new posts appear immediately.
 */


// Reject oversized payloads before buffering them into memory. Outrank batches
// are small; a few MB is generous headroom for a legitimate publish.
const MAX_BODY_BYTES = 5 * 1024 * 1024; // 5 MB
// Cap the number of articles processed in a single delivery so one request
// cannot tie up the function for an unbounded number of serial DB round-trips.
const MAX_ARTICLES = 100;

/**
 * One article after readArticle. Each field holds what the route used before
 * this type existed, so an article the old cast stored is stored the same way:
 * the text fields are strings, the dates keep their raw JSON value (main's
 * `new Date(value)` parsed an epoch number too), and tags is always a list.
 */
type OutrankArticle = {
  id?: string;
  title?: string;
  content_markdown?: string;
  content_html?: string;
  meta_description?: string;
  description?: string;
  created_at?: unknown;
  published_at?: unknown;
  image_url?: string;
  image_alt?: string;
  slug?: string;
  tags: string[];
};

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null;
}

// The route calls a string method on these, so before this check any other
// type threw a TypeError that rejected the whole delivery (#708). A wrong type
// is now a permanent skip for that article. A null counts as absent, as it
// always has (`article.slug?.trim() || title`).
const STRING_METHOD_FIELDS = [
  "title",
  "content_markdown",
  "content_html",
  "slug",
] as const;

// The route trims these inside the upsert try, so a wrong type used to throw
// there and fail the article as a retryable upsert error. A wrong type is now
// ignored, the same as an absent field (`meta_description ?? description`,
// then `|| null`).
const DESCRIPTION_FIELDS = ["meta_description", "description"] as const;

// The route handed these to node-postgres untouched, so a number, a boolean or
// an object was stored as the text the driver writes for it. toColumnText
// writes that same text, so those rows do not change.
const PASS_THROUGH_FIELDS = ["image_url", "image_alt"] as const;

/** Quote one element of a Postgres array literal, as node-postgres does. */
function quoteArrayElement(text: string): string {
  return `"${text.replace(/\\/g, "\\\\").replace(/"/g, '\\"')}"`;
}

/**
 * The text node-postgres writes when a JSON value is bound to a text column
 * (`prepareValue` in pg/lib/utils.js): a string as is, an array as a Postgres
 * array literal, an object as JSON, anything else through toString. null and
 * undefined stay absent.
 */
function toColumnText(value: unknown): string | undefined {
  if (value === undefined || value === null) return undefined;
  if (typeof value === "string") return value;
  if (Array.isArray(value)) {
    const elements = value.map((item: unknown) => {
      if (item === undefined || item === null) return "NULL";

      if (Array.isArray(item)) return toColumnText(item) as string;

      return quoteArrayElement(toColumnText(item) as string);
    });

    return `{${elements.join(",")}}`;
  }
  if (typeof value === "object") return JSON.stringify(value);

  return String(value);
}

type ArticleRead =
  | { article: OutrankArticle; reason?: undefined }
  | { article?: undefined; reason: string };

/**
 * Read one untrusted array element into an OutrankArticle. An element that is
 * not an object, or a field the route would have called a string method on,
 * returns a permanent skip reason instead. The reason names the field, never
 * its value, so no article content reaches the reply.
 */
function readArticle(value: unknown): ArticleRead {
  if (!isRecord(value) || Array.isArray(value)) {
    return { reason: "article is not an object" };
  }

  // normalizeTags already drops a non-array and every non-string entry.
  const article: OutrankArticle = { tags: normalizeTags(value.tags) };

  for (const field of STRING_METHOD_FIELDS) {
    const fieldValue = value[field];

    if (fieldValue === undefined || fieldValue === null) continue;
    if (typeof fieldValue !== "string") {
      return { reason: `invalid ${field}: expected a string` };
    }
    article[field] = fieldValue;
  }
  for (const field of DESCRIPTION_FIELDS) {
    const fieldValue = value[field];

    if (typeof fieldValue === "string") article[field] = fieldValue;
  }
  for (const field of PASS_THROUGH_FIELDS) {
    article[field] = toColumnText(value[field]);
  }
  // The route checks `!article.id`, so a falsy id (0, false, "") stays
  // absent and is skipped as missing, as before. Any other id was stored as
  // the driver's text for it.
  article.id = value.id ? toColumnText(value.id) : undefined;
  // Dates keep their raw value: parsePublishedAt reads them as it always has.
  article.published_at = value.published_at;
  article.created_at = value.created_at;

  return { article };
}

/**
 * Verify a per-request HMAC-SHA256 signature over the raw body. Returns false
 * when no signing secret is configured (so the caller can fall back to the
 * static bearer token).
 */
function isSignatureValid(rawBody: string, header: string | null): boolean {
  const secret = env.OUTRANK_WEBHOOK_SIGNING_SECRET;
  if (!secret || !header) return false;

  // Accept either a bare hex digest or a `sha256=<hex>` prefixed value.
  const provided = header.startsWith("sha256=")
    ? header.slice("sha256=".length).trim()
    : header.trim();

  const expected = createHmac("sha256", secret).update(rawBody).digest("hex");

  const encoder = new TextEncoder();
  const providedBuf = encoder.encode(provided.toLowerCase());
  const expectedBuf = encoder.encode(expected);
  if (providedBuf.length !== expectedBuf.length) return false;
  return timingSafeEqual(providedBuf, expectedBuf);
}

function isBearerAuthorized(req: Request): boolean {
  const expected = env.OUTRANK_WEBHOOK_TOKEN;
  if (!expected) return false;
  const header = req.headers.get("authorization");
  if (!header || !header.startsWith("Bearer ")) return false;
  return timingSafeEqualSecret(header.slice("Bearer ".length).trim(), expected);
}

function slugify(input: string): string {
  return input
    .toString()
    .toLowerCase()
    .normalize("NFKD")
    .replace(/[̀-ͯ]/g, "")
    .replace(/[^a-z0-9]+/g, "-")
    .replace(/^-+|-+$/g, "")
    .slice(0, 120);
}

const LOCALE = "en";

/**
 * Return true when `slug` is free within the locale, i.e. not already claimed
 * by a DIFFERENT external article. (A row owned by `externalId` itself is fine
 * — the upsert resolves that on the externalId conflict target.)
 */
async function isSlugFree(slug: string, externalId: string): Promise<boolean> {
  const existing = await db
    .select({ id: blogPosts.id })
    .from(blogPosts)
    .where(
      and(
        eq(blogPosts.locale, LOCALE),
        eq(blogPosts.slug, slug),
        ne(blogPosts.externalId, externalId),
      ),
    )
    .limit(1);
  return existing.length === 0;
}

/** `desired` with `-<suffix>` added, cut so the whole slug stays within 120. */
function suffixedSlug(desired: string, suffix: string): string {
  return `${desired.slice(0, 120 - (suffix.length + 1))}-${suffix}`;
}

/** The slug the article's own row holds, or undefined on a first delivery. */
async function readStoredSlug(externalId: string): Promise<string | undefined> {
  const [stored] = await db
    .select({ slug: blogPosts.slug })
    .from(blogPosts)
    .where(eq(blogPosts.externalId, externalId))
    .limit(1);
  return stored?.slug;
}

/**
 * Resolve a slug that is unique within the locale. A re-delivered article whose
 * desired slug has not changed keeps the slug it is published at, even when the
 * plain one has become free since: moving it would leave its indexed and linked
 * URL a 404 (#2952). Otherwise, if the desired slug is
 * already taken by a DIFFERENT external article, append a suffix derived from
 * the external id so the new article still persists instead of throwing a
 * (locale, slug) unique violation. The first candidate is verified too — and if
 * it is also taken (e.g. duplicate-title articles whose external ids share the
 * leading 8 alphanumerics) we widen the suffix and finally fall back to the
 * full external id, which is globally unique, so a free slug is guaranteed.
 */
async function resolveUniqueSlug(
  desired: string,
  externalId: string,
): Promise<string> {
  const sanitizedId = externalId.replace(/[^a-z0-9]+/gi, "").toLowerCase();

  // The plain slug, then progressively longer slices of the external id, then
  // the full id, so articles that collide on a short shared prefix still
  // resolve to distinct slugs. Each candidate is verified before use.
  const candidates = [
    desired,
    ...[8, 16, sanitizedId.length]
      .map((length) => sanitizedId.slice(0, length))
      .filter(Boolean)
      .map((suffix) => suffixedSlug(desired, suffix)),
  ];
  const timestamped = (stamp: string) =>
    suffixedSlug(desired, `${sanitizedId || "post"}-${stamp}`);

  // The stored slug was made from this same desired slug when it is one of the
  // forms this function gives out, the timestamped last resort included.
  const stored = await readStoredSlug(externalId);
  if (
    stored !== undefined &&
    (candidates.includes(stored) ||
      stored === timestamped(stored.slice(stored.lastIndexOf("-") + 1)))
  ) {
    return stored;
  }

  for (const candidate of candidates) {
    if (await isSlugFree(candidate, externalId)) return candidate;
  }

  // Last resort: a timestamp keeps the slug unique even when the external id
  // alone somehow still collides, so the article persists rather than being
  // dropped on a unique violation.
  return timestamped(Date.now().toString(36));
}

function escapeHtml(value: string): string {
  return value
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;")
    .replace(/'/g, "&#39;");
}

function markdownToHtml(markdown: string): string {
  return markdown
    .trim()
    .split(/\n{2,}/)
    .map((block) => {
      const text = escapeHtml(block.trim());
      if (!text) return "";

      const heading = text.match(/^(#{1,3})\s+(.+)$/);
      if (heading) {
        const level = heading[1].length;
        return `<h${level}>${heading[2]}</h${level}>`;
      }

      return `<p>${text.replace(/\n/g, "<br />")}</p>`;
    })
    .filter(Boolean)
    .join("\n");
}

function parsePublishedAt(article: OutrankArticle): {
  publishedAt?: Date;
  error?: string;
} {
  const candidate = article.published_at ?? article.created_at;
  if (!candidate) return {};

  // The same conversion `new Date(candidate)` made on the raw JSON value: a
  // number (or true) is an epoch in ms, anything else is read as its text.
  const parsed =
    typeof candidate === "number" || typeof candidate === "boolean"
      ? new Date(Number(candidate))
      : new Date(String(candidate));
  if (Number.isNaN(parsed.getTime())) {
    const field = article.published_at ? "published_at" : "created_at";
    return { error: `invalid ${field}: ${String(candidate)}` };
  }

  return { publishedAt: parsed };
}

function normalizeTags(tags: unknown): string[] {
  if (!Array.isArray(tags)) return [];

  return tags
    .filter((tag: unknown): tag is string => typeof tag === "string")
    .map((tag) => tag.trim())
    .filter(Boolean)
    .slice(0, 12);
}

/** Why a delivery was refused before any article was read (#3003). */
type RejectionReason =
  | "declared_too_large"
  | "bearer_refused"
  | "streamed_too_large"
  | "signature_refused"
  | "unsupported_event_type"
  | "no_articles"
  | "too_many_articles";

/** The longest event_type a rejection line repeats. */
const MAX_LOGGED_EVENT_TYPE = 40;

/**
 * Log ONE line for a refused delivery, then return its reply untouched.
 *
 * The website's only server log is its console (Workers Logs), so without this
 * line a token that drifted between Infisical and Outrank refuses every post
 * and leaves no trace (#3003). Only safe fields are logged: header PRESENCE as
 * booleans, never the authorization header, the signature, the token, the body
 * or any article text.
 */
function rejected(
  req: Request,
  reason: RejectionReason,
  response: Response,
  extra: { articleCount?: number | null; eventType?: string } = {},
): Response {
  console.warn("[add-blog-post] delivery rejected", {
    reason,
    status: response.status,
    contentType: req.headers.get("content-type"),
    contentLength: req.headers.get("content-length"),
    signingEnabled: Boolean(env.OUTRANK_WEBHOOK_SIGNING_SECRET),
    hasAuthorizationHeader: req.headers.has("authorization"),
    hasSignatureHeader:
      req.headers.has("x-outrank-signature") ||
      req.headers.has("outrank-signature"),
    ...extra,
  });

  return response;
}

/**
 * Size-check, authenticate and buffer the delivery. Returns the raw body, or
 * the 413 / 401 / 400 reply to send instead.
 */
async function readAuthorizedBody(
  req: Request,
): Promise<{ rawBody: string } | Response> {
  // A declared oversize body is refused before auth, as it always was.
  // readBoundedText below caps a body that declares no length (#2904).
  if (declaresLengthOver(req, MAX_BODY_BYTES)) {
    return rejected(req, "declared_too_large", payloadTooLarge());
  }

  // Signature verification needs the raw bytes, so we can only HMAC-check after
  // buffering the body. The bearer token, by contrast, is independent of the
  // payload — so when HMAC signing is disabled (the normal direct-Outrank
  // setup) reject a bad bearer token BEFORE allocating the body, instead of
  // buffering an unsigned, unauthenticated request.
  const signature =
    req.headers.get("x-outrank-signature") ??
    req.headers.get("outrank-signature");
  const signingEnabled = Boolean(env.OUTRANK_WEBHOOK_SIGNING_SECRET);
  if (!signingEnabled && !isBearerAuthorized(req)) {
    return rejected(
      req,
      "bearer_refused",
      Response.json({ error: "Invalid access token" }, { status: 401 }),
    );
  }

  // Read the raw body once, capped at MAX_BODY_BYTES as it streams (#2904),
  // so we can verify an HMAC signature over the exact bytes.
  let rawBody: string;
  try {
    const text = await readBoundedText(req, MAX_BODY_BYTES);
    // The declared length was checked above, so a reply here is the
    // streaming cap.
    if (text instanceof Response) {
      return rejected(req, "streamed_too_large", text);
    }
    rawBody = text;
  } catch (err) {
    // Log only the content type, never a header that carries the token or a
    // signature: this line is the one trace a rejected delivery leaves.
    console.error("[add-blog-post] could not read request body", {
      contentType: req.headers.get("content-type"),
      err,
    });
    return Response.json({ error: "Invalid body" }, { status: 400 });
  }

  // When signing is enabled, prefer HMAC signature verification but still fall
  // back to the static bearer token for callers that have not migrated to
  // signing. (When signing is disabled the bearer token was already verified
  // above before the body was buffered.)
  if (signingEnabled) {
    const authorized =
      isSignatureValid(rawBody, signature) || isBearerAuthorized(req);
    if (!authorized) {
      return rejected(
        req,
        "signature_refused",
        Response.json({ error: "Invalid access token" }, { status: 401 }),
      );
    }
  }

  return { rawBody };
}

/**
 * Parse the body and read the `publish_articles` envelope. Returns the raw
 * article array, or the 400 / 413 reply to send instead.
 */
function readArticlesEnvelope(
  req: Request,
  rawBody: string,
): { rawArticles: unknown[] } | Response {
  let parsed: unknown;
  try {
    parsed = JSON.parse(rawBody);
  } catch (err) {
    // The byte count, the content type and the error's name, never the body.
    // The SyntaxError's message quotes the start of the input (a short body
    // in full), so neither the message nor the error object is logged here.
    console.error("[add-blog-post] request body is not valid JSON", {
      contentType: req.headers.get("content-type"),
      bodyBytes: new TextEncoder().encode(rawBody).byteLength,
      errorName: err instanceof Error ? err.name : typeof err,
    });
    return Response.json({ error: "Invalid JSON" }, { status: 400 });
  }

  // The body is third-party JSON of an unproven shape, so read the envelope
  // through explicit checks instead of asserting the whole payload.
  const eventType = isRecord(parsed) ? parsed.event_type : undefined;

  if (eventType !== "publish_articles") {
    const shown = String(eventType);

    return rejected(
      req,
      "unsupported_event_type",
      Response.json(
        { error: `Unsupported event_type: ${shown}` },
        { status: 400 },
      ),
      { eventType: shown.slice(0, MAX_LOGGED_EVENT_TYPE) },
    );
  }

  const data = isRecord(parsed) ? parsed.data : undefined;
  const rawArticles = isRecord(data) ? data.articles : undefined;

  const articles = z.array(z.unknown()).min(1).safeParse(rawArticles);
  if (!articles.success) {
    return rejected(
      req,
      "no_articles",
      Response.json({ error: "No articles in payload" }, { status: 400 }),
      // null: the payload carried no articles array at all.
      { articleCount: Array.isArray(rawArticles) ? rawArticles.length : null },
    );
  }

  // Only the array itself is proven above. Each element is read through
  // prepareArticle in POST's loop, so a malformed article becomes a permanent
  // skip for that index and later articles in the delivery still run.
  if (articles.data.length > MAX_ARTICLES) {
    return rejected(
      req,
      "too_many_articles",
      Response.json(
        {
          error: `Too many articles: ${articles.data.length} (max ${MAX_ARTICLES})`,
        },
        { status: 413 },
      ),
      { articleCount: articles.data.length },
    );
  }

  return { rawArticles: articles.data };
}

/** One validated article, ready for upsertArticle. */
type PreparedArticle = {
  externalId: string;
  baseSlug: string;
  title: string;
  description: string | null;
  markdown: string;
  html: string;
  imageUrl: string | null;
  imageAlt: string;
  tags: string[];
  publishedAt?: Date;
};

/**
 * Read and validate one untrusted array element. Returns the prepared row, or
 * the permanent skip reason for that index.
 */
function prepareArticle(
  raw: unknown,
): { row: PreparedArticle; reason?: undefined } | { reason: string } {
  const read = readArticle(raw);

  if (read.reason !== undefined) return { reason: read.reason };

  const { article } = read;
  const markdown = article.content_markdown?.trim() ?? "";
  // Outrank's HTML is third-party content rendered raw on the main origin,
  // so only the allow-listed article markup is stored (#2009). HTML that
  // sanitises to nothing falls back to the markdown, as empty HTML did.
  const html =
    sanitizeBlogHtml(article.content_html?.trim() ?? "").trim() ||
    sanitizeBlogHtml(markdownToHtml(markdown));
  const description = article.meta_description ?? article.description;

  if (!article.id || !article.title?.trim() || (!markdown && !html)) {
    return { reason: "missing id/title/content" };
  }

  const title = article.title.trim();
  const slugSource = article.slug?.trim() || title;
  const baseSlug = slugify(slugSource);

  if (!baseSlug) return { reason: "slug resolved to empty string" };

  // Validate published_at/created_at before either reaches the driver: an Invalid Date
  // makes node-postgres throw RangeError on serialization, which would
  // otherwise be swallowed as a silent skip.
  const { publishedAt, error: publishedAtError } = parsePublishedAt(article);

  if (publishedAtError) return { reason: publishedAtError };

  return {
    row: {
      externalId: article.id,
      baseSlug,
      title,
      description: description?.trim() || null,
      markdown,
      html,
      imageUrl: article.image_url ?? null,
      imageAlt: article.image_alt ?? title,
      tags: article.tags,
      publishedAt,
    },
  };
}

/** Insert the article, or update the row that already holds its external id. */
async function upsertArticle(
  row: PreparedArticle,
): Promise<{ id: string; slug: string }> {
  // Avoid a (locale, slug) unique violation when a different article has
  // already claimed this slug.
  const slug = await resolveUniqueSlug(row.baseSlug, row.externalId);
  // The columns the insert and the update both write.
  const columns = {
    slug,
    title: row.title,
    description: row.description,
    contentMarkdown: row.markdown,
    contentHtml: row.html,
    imageUrl: row.imageUrl,
    imageAlt: row.imageAlt,
    tags: row.tags,
    // On first insert an absent date falls back to the column default
    // (now()). On update, publishedAt is only overwritten when the payload
    // supplied a date, so a re-publish without created_at does not reset
    // ordering state.
    ...(row.publishedAt ? { publishedAt: row.publishedAt } : {}),
  };

  const [inserted] = await db
    .insert(blogPosts)
    .values({
      externalId: row.externalId,
      source: "outrank",
      locale: LOCALE,
      ...columns,
    })
    .onConflictDoUpdate({
      target: blogPosts.externalId,
      set: { ...columns, updatedAt: new Date() },
    })
    .returning({ id: blogPosts.id, slug: blogPosts.slug });

  return inserted;
}

export async function POST(req: Request) {
  const body = await readAuthorizedBody(req);

  if (body instanceof Response) return body;

  const envelope = readArticlesEnvelope(req, body.rawBody);

  if (envelope instanceof Response) return envelope;

  const { rawArticles } = envelope;
  const processed: Array<{ id: string; slug: string }> = [];
  const skipped: Array<{ index: number; reason: string }> = [];
  // Track whether any skip was a TRANSIENT failure (e.g. a DB upsert error)
  // rather than a permanent validation error. Only transient failures justify
  // a non-2xx that asks the sender to retry; a payload whose articles are all
  // permanently invalid must not be retried forever.
  let hadTransientFailure = false;

  for (let i = 0; i < rawArticles.length; i++) {
    const prepared = prepareArticle(rawArticles[i]);

    if (prepared.reason !== undefined) {
      skipped.push({ index: i, reason: prepared.reason });
      continue;
    }

    const { row } = prepared;

    try {
      const [previous] = await db
        .select({ slug: blogPosts.slug })
        .from(blogPosts)
        .where(eq(blogPosts.externalId, row.externalId))
        .limit(1);
      const saved = await upsertArticle(row);

      processed.push({ id: saved.id, slug: saved.slug });

      await expirePage(new URL(`/en/blog/${saved.slug}`, req.url));
      if (previous && previous.slug !== saved.slug)
        await expirePage(new URL(`/en/blog/${previous.slug}`, req.url));
    } catch (err) {
      console.error("[add-blog-post] upsert failed", {
        externalId: row.externalId,
        err,
      });
      // A thrown upsert is treated as transient (DB outage, constraint, etc.)
      // so the delivery is retryable.
      hadTransientFailure = true;
      skipped.push({
        index: i,
        reason: err instanceof Error ? err.message : "upsert failed",
      });
    }
  }

  if (processed.length > 0) {
    await expirePage(new URL("/en/blog", req.url));
    await expirePage(new URL("/sitemap.xml",req.url));
  }

  // If any article hit a TRANSIENT failure (a DB upsert threw), return a
  // non-2xx so the sender retries the delivery instead of treating the silent
  // failure as success (#2071). The articles that did save are safe to send
  // again: the upsert is keyed on external_id, so a retry updates their rows
  // and never adds a second one. Validation-only skips are permanent
  // client/data errors — retrying them never succeeds — so those return 2xx.
  if (hadTransientFailure) {
    return Response.json(
      {
        message:
          processed.length === 0
            ? "Webhook failed: no articles were persisted"
            : "Webhook failed: some articles were not persisted",
        processed: processed.length,
        skipped: skipped.length,
        ...(processed.length > 0 ? { articles: processed } : {}),
        skippedDetails: skipped,
      },
      { status: 500 },
    );
  }

  return Response.json({
    message: "Webhook processed successfully",
    processed: processed.length,
    skipped: skipped.length,
    articles: processed,
    ...(skipped.length > 0 ? { skippedDetails: skipped } : {}),
  });
}

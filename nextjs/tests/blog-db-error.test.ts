import assert from "node:assert/strict";
import { before, describe, test } from "node:test";

import type { SQL } from "drizzle-orm";
import { PgDialect } from "drizzle-orm/pg-core";

import { moduleMock, moduleUrl } from "./module-mock";

let select: () => unknown;
moduleMock.module(moduleUrl("../src/db/index.ts"), {
  namedExports: { db: { select: () => select() } },
});

const dbDown = () => {
  throw new Error("ECONNREFUSED 127.0.0.1:5432");
};
// The blog reads the list as select().from().where(locale).orderBy() and one
// post as select().from().where(locale and slug).limit(1). The stub renders
// the real where clause and answers with the rows it matches, so a slug
// lookup finds only its own row (blog-post-query-columns.test.ts pins the SQL).
const dialect = new PgDialect();
type StubRow = { locale: string; slug: string };
const tableWith = (rows: StubRow[]) => () => ({
  from: () => ({
    where: (condition: SQL) => {
      const [locale, slug] = dialect.sqlToQuery(condition).params;
      const matching = rows.filter(
        (item) =>
          item.locale === locale && (slug === undefined || item.slug === slug),
      );
      return {
        orderBy: async () => matching,
        limit: async (count: number) => matching.slice(0, count),
      };
    },
  }),
});

const row = {
  id: "row-1",
  externalId: "art-1",
  source: "outrank",
  locale: "en",
  slug: "a-real-post",
  title: "A real post",
  description: null,
  contentMarkdown: "",
  contentHtml: "<p>Body</p>",
  imageUrl: null,
  imageAlt: null,
  tags: [],
  publishedAt: new Date("2026-01-01T00:00:00.000Z"),
  createdAt: new Date("2026-01-01T00:00:00.000Z"),
  updatedAt: new Date("2026-01-01T00:00:00.000Z"),
};

type Blog = typeof import("../src/content/blog");
let blog: Blog;
let sitemap: typeof import("../app/sitemap").default;
before(async () => {
  blog = await import("../src/content/blog");
  ({ default: sitemap } = await import("../app/sitemap"));
});
const blogUrl = "https://www.hyperwhisper.com/en/blog/a-real-post";

// The posts written in src/content/code-posts, newest first.
const CODE_SLUGS = [
  "video-transcription-software",
  "video-audio-transcription",
  "most-accurate-dictation-software",
  "deposition-transcription",
  "coding-by-voice",
  "medical-voice-recognition",
  "medical-dictation-examples",
  "dictate-in-gmail",
  "dictation-not-working-on-mac",
  "how-to-use-dictation-on-a-mac",
  "legal-transcription-software",
  "offline-speech-to-text",
  "free-speech-to-text-software",
  "speaker-identification",
  "medical-dragon-dictation-software",
  "speaker-diarization",
  "speech-to-text-accuracy",
  "whisper-text-to-speech",
  "voicemail-to-text",
  "ai-apps-for-iphone",
  "best-dictation-software-for-windows",
  "how-to-transcribe-audio-to-text",
  "best-dictation-programs",
  "hyperwhisper-vs-wispr-flow",
  "hyperwhisper-vs-superwhisper",
  "hipaa-compliant-transcription",
  "hyperwhisper-vs-handy-vs-fluidvoice",
  "speech-to-text-in-spanish",
  "best-voice-to-text-app",
  "free-speech-to-text-app",
  "best-voice-recognition-software",
  "medical-dictation-software-mac",
  "hyperwhisper-vs-voiceink",
  "best-dictation-software",
  "mac-voice-dictation-software",
  "best-dictation-software-for-writers",
  "hyperwhisper-vs-spokenly",
  "best-ai-writing-assistant",
  "audio-file-transcription",
  "cloud-productivity-apps",
  "hyperwhisper-vs-speechify",
  "hyperwhisper-vs-macwhisper",
  "hyperwhisper-vs-willow-voice",
  "hyperwhisper-vs-voibe",
  "hyperwhisper-vs-aqua-voice",
  "hyperwhisper-vs-typeless",
  "speech-to-text-real-time-streaming-comparison",
];

describe("at runtime (a background revalidation)", () => {
  test("a database error rejects every blog read instead of reporting no posts", async () => {
    select = dbDown;
    await assert.rejects(blog.getBlogPosts(), /ECONNREFUSED/);
    await assert.rejects(blog.getBlogPost("a-real-post"), /ECONNREFUSED/);
    await assert.rejects(blog.getAllBlogPosts(), /ECONNREFUSED/);
  });

  test("a code post still renders with the database down: its slug never queries", async () => {
    select = dbDown;
    const post = await blog.getBlogPost("hyperwhisper-vs-spokenly");
    assert.match(post?.frontMatter.title ?? "", /HyperWhisper vs Spokenly/);
  });

  test("a database error rejects the sitemap instead of dropping the posts", async () => {
    select = dbDown;
    await assert.rejects(sitemap(), /ECONNREFUSED/);
  });

  test("an empty table is not a failure: only the code posts, and an unknown slug is null", async () => {
    select = tableWith([]);
    assert.deepEqual(
      (await blog.getBlogPosts()).map((post) => post.slug),
      CODE_SLUGS,
    );
    assert.equal(await blog.getBlogPost("a-real-post"), null);
  });

  test("a healthy database lists the post, renders it and puts it in the sitemap", async () => {
    select = tableWith([row]);
    assert.deepEqual(
      (await blog.getBlogPosts()).map((post) => post.slug),
      [...CODE_SLUGS, "a-real-post"],
    );
    assert.equal((await blog.getBlogPost("a-real-post"))?.html, "<p>Body</p>");
    assert.ok((await sitemap()).some((entry) => entry.url === blogUrl));
  });
});

test("the build needs no database, and a failed first request cannot populate a partial blog", async () => {
  const { default: config } = await import("../react-router.config");
  assert.equal(config.ssr, true);
  assert.ok(!("prerender" in config) || !config.prerender);
  select = dbDown;
  await assert.rejects(blog.getBlogPosts(), /ECONNREFUSED/);
  await assert.rejects(sitemap(), /ECONNREFUSED/);
  select = tableWith([row]);
  assert.ok((await sitemap()).some((entry) => entry.url === blogUrl));
});

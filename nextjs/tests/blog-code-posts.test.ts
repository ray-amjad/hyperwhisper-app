/**
 * Posts written in the repo (src/content/code-posts) list, render and enter the
 * sitemap like a stored Outrank post, and a code post with the same slug
 * replaces a stored row. Drives the real blog loader and the real sitemap();
 * the database is mocked, as in blog-db-error.test.ts.
 */
import assert from "node:assert/strict";
import { before, test } from "node:test";

import type { SQL } from "drizzle-orm";
import { PgDialect } from "drizzle-orm/pg-core";

import {
  CREDIT_FEE_RATE,
  MIN_CREDIT_DOLLARS,
} from "../src/server/http/api/checkout/credits/validation";
import { moduleMock, moduleUrl } from "./module-mock";

import { seoYear } from "../src/content/seo-year";

const YEAR = seoYear();

// The list is select().from().where(locale).orderBy(); one post is
// select().from().where(locale and slug).limit(1). The stub renders the real
// where clause and answers with the rows it matches.
const dialect = new PgDialect();
let rows: Array<{ locale: string; slug: string }> = [];
moduleMock.module(moduleUrl("../src/db/index.ts"), {
  namedExports: {
    db: {
      select: () => ({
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
      }),
    },
  },
});


const SLUG = "hyperwhisper-vs-spokenly";
const URL_ = `https://www.hyperwhisper.com/en/blog/${SLUG}`;
const THREE_WAY_SLUG = "hyperwhisper-vs-handy-vs-fluidvoice";
const THREE_WAY_URL = `https://www.hyperwhisper.com/en/blog/${THREE_WAY_SLUG}`;
const WINDOWS_SLUG = "best-dictation-software-for-windows";
const WINDOWS_URL = `https://www.hyperwhisper.com/en/blog/${WINDOWS_SLUG}`;
const FREE_SLUG = "free-speech-to-text-app";
const FREE_URL = `https://www.hyperwhisper.com/en/blog/${FREE_SLUG}`;
const UMBRELLA_SLUG = "best-dictation-software";
const UMBRELLA_URL = `https://www.hyperwhisper.com/en/blog/${UMBRELLA_SLUG}`;
const MAC_SLUG = "mac-voice-dictation-software";
const MAC_URL = `https://www.hyperwhisper.com/en/blog/${MAC_SLUG}`;
const WRITERS_SLUG = "best-dictation-software-for-writers";
const WRITERS_URL = `https://www.hyperwhisper.com/en/blog/${WRITERS_SLUG}`;
const VOICE_SLUG = "best-voice-recognition-software";
const VOICE_URL = `https://www.hyperwhisper.com/en/blog/${VOICE_SLUG}`;
const MEDICAL_DRAGON_SLUG = "medical-dragon-dictation-software";
const MEDICAL_MAC_SLUG = "medical-dictation-software-mac";
const SUPERWHISPER_SLUG = "hyperwhisper-vs-superwhisper";
const WISPR_FLOW_SLUG = "hyperwhisper-vs-wispr-flow";
const VOICEINK_SLUG = "hyperwhisper-vs-voiceink";
const GOOD_SLUG = "good-dictation-software";
const VOICE_TO_TEXT_SLUG = "best-voice-to-text-app";
const VOICE_TO_TEXT_URL = `https://www.hyperwhisper.com/en/blog/${VOICE_TO_TEXT_SLUG}`;
const FREE_SOFTWARE_SLUG = "free-speech-to-text-software";
const FREE_SOFTWARE_URL = `https://www.hyperwhisper.com/en/blog/${FREE_SOFTWARE_SLUG}`;
const TRANSCRIBE_SLUG = "how-to-transcribe-audio-to-text";
const TRANSCRIBE_URL = `https://www.hyperwhisper.com/en/blog/${TRANSCRIBE_SLUG}`;
const IPHONE_SLUG = "ai-apps-for-iphone";
const IPHONE_URL = `https://www.hyperwhisper.com/en/blog/${IPHONE_SLUG}`;
const SPANISH_SLUG = "speech-to-text-in-spanish";
const SPANISH_URL = `https://www.hyperwhisper.com/en/blog/${SPANISH_SLUG}`;
const HIPAA_SLUG = "hipaa-compliant-transcription";
const HIPAA_URL = `https://www.hyperwhisper.com/en/blog/${HIPAA_SLUG}`;
const PROGRAMS_SLUG = "best-dictation-programs";
const PROGRAMS_URL = `https://www.hyperwhisper.com/en/blog/${PROGRAMS_SLUG}`;
const VOICEMAIL_SLUG = "voicemail-to-text";
const VOICEMAIL_URL = `https://www.hyperwhisper.com/en/blog/${VOICEMAIL_SLUG}`;
const WHISPER_TTS_SLUG = "whisper-text-to-speech";
const WHISPER_TTS_URL = `https://www.hyperwhisper.com/en/blog/${WHISPER_TTS_SLUG}`;
const DIARIZATION_SLUG = "speaker-diarization";
const DIARIZATION_URL = `https://www.hyperwhisper.com/en/blog/${DIARIZATION_SLUG}`;
const IDENTIFICATION_SLUG = "speaker-identification";
const IDENTIFICATION_URL = `https://www.hyperwhisper.com/en/blog/${IDENTIFICATION_SLUG}`;
const ACCURACY_SLUG = "speech-to-text-accuracy";
const ACCURACY_URL = `https://www.hyperwhisper.com/en/blog/${ACCURACY_SLUG}`;
const OFFLINE_SLUG = "offline-speech-to-text";
const OFFLINE_URL = `https://www.hyperwhisper.com/en/blog/${OFFLINE_SLUG}`;
const DICTATION_BROKEN_SLUG = "dictation-not-working-on-mac";
const DICTATION_BROKEN_URL = `https://www.hyperwhisper.com/en/blog/${DICTATION_BROKEN_SLUG}`;
const DICTATION_MAC_DUP_SLUG = "dictation-mac-not-working";
const HOW_TO_DICTATION_SLUG = "how-to-use-dictation-on-a-mac";
const HOW_TO_DICTATION_URL = `https://www.hyperwhisper.com/en/blog/${HOW_TO_DICTATION_SLUG}`;
const LEGAL_SLUG = "legal-transcription-software";
const LEGAL_URL = `https://www.hyperwhisper.com/en/blog/${LEGAL_SLUG}`;
const MEDICAL_VOICE_SLUG = "medical-voice-recognition";
const MEDICAL_VOICE_URL = `https://www.hyperwhisper.com/en/blog/${MEDICAL_VOICE_SLUG}`;
const MEDICAL_VOICE_DUP_SLUG = "medical-voice-recognition-software";
const GMAIL_SLUG = "dictate-in-gmail";
const GMAIL_URL = `https://www.hyperwhisper.com/en/blog/${GMAIL_SLUG}`;
const MEDICAL_EXAMPLES_SLUG = "medical-dictation-examples";
const MEDICAL_EXAMPLES_URL = `https://www.hyperwhisper.com/en/blog/${MEDICAL_EXAMPLES_SLUG}`;
const MOST_ACCURATE_SLUG = "most-accurate-dictation-software";
const MOST_ACCURATE_URL = `https://www.hyperwhisper.com/en/blog/${MOST_ACCURATE_SLUG}`;
const DEPOSITION_SLUG = "deposition-transcription";
const DEPOSITION_URL = `https://www.hyperwhisper.com/en/blog/${DEPOSITION_SLUG}`;
const CODING_VOICE_SLUG = "coding-by-voice";
const CODING_VOICE_URL = `https://www.hyperwhisper.com/en/blog/${CODING_VOICE_SLUG}`;
const VIDEO_TRANSCRIPTION_SLUG = "video-transcription-software";
const VIDEO_TRANSCRIPTION_URL = `https://www.hyperwhisper.com/en/blog/${VIDEO_TRANSCRIPTION_SLUG}`;
const VIDEO_AUDIO_SLUG = "video-audio-transcription";
const VIDEO_AUDIO_URL = `https://www.hyperwhisper.com/en/blog/${VIDEO_AUDIO_SLUG}`;
const AQUA_SLUG = "hyperwhisper-vs-aqua-voice";
const AQUA_URL = `https://www.hyperwhisper.com/en/blog/${AQUA_SLUG}`;

let blog: typeof import("../src/content/blog");
let sitemap: typeof import("../app/sitemap").default;
before(async () => {
  blog = await import("../src/content/blog");
  ({ default: sitemap } = await import("../app/sitemap"));
});

const stored = (slug: string, date: string, html = "<p>Stored</p>") => ({
  id: slug,
  externalId: slug,
  source: "outrank",
  locale: "en",
  slug,
  title: slug,
  description: null as string | null,
  contentMarkdown: "",
  contentHtml: html,
  imageUrl: null,
  imageAlt: null,
  tags: [],
  publishedAt: new Date(date),
  createdAt: new Date(date),
  updatedAt: new Date(date),
});

const comparisons = [
  "hyperwhisper-vs-macwhisper",
  "hyperwhisper-vs-speechify",
  "hyperwhisper-vs-typeless",
  "hyperwhisper-vs-voibe",
  "hyperwhisper-vs-willow-voice",
];
const pricingPosts = [
  ...comparisons,
  "best-ai-writing-assistant",
  "cloud-productivity-apps",
  "speech-to-text-real-time-streaming-comparison",
];

const restoredOriginals = [
  {
    slug: "audio-file-transcription",
    date: "2026-06-09T10:11:28.505Z",
    length: 26025,
  },
  {
    slug: "best-ai-writing-assistant",
    date: "2026-08-18T10:30:15.742Z",
    length: 36604,
  },
  {
    slug: "cloud-productivity-apps",
    date: "2026-05-29T09:41:19.055Z",
    length: 38147,
  },
  {
    slug: "hyperwhisper-vs-macwhisper",
    date: "2026-02-18T00:00:00.000Z",
    length: 15556,
  },
  {
    slug: "hyperwhisper-vs-speechify",
    date: "2026-02-19T00:00:00.000Z",
    length: 15448,
  },
  {
    slug: "hyperwhisper-vs-typeless",
    date: "2026-02-12T00:00:00.000Z",
    length: 11003,
  },
  {
    slug: "hyperwhisper-vs-voibe",
    date: "2026-02-16T00:00:00.000Z",
    length: 13026,
  },
  {
    slug: "hyperwhisper-vs-willow-voice",
    date: "2026-02-17T00:00:00.000Z",
    length: 14222,
  },
  {
    slug: "speech-to-text-real-time-streaming-comparison",
    date: "2026-02-10T00:00:00.000Z",
    length: 12152,
  },
] as const;

test("restored posts keep their original publication dates and at least 85% of the original HTML", async () => {
  rows = restoredOriginals.map(({ slug }) =>
    stored(slug, "2026-01-01", "<p>Short stored replacement</p>"),
  );
  const summaries = await blog.getBlogPosts();
  for (const { slug, date, length } of restoredOriginals) {
    const post = await blog.getBlogPost(slug);
    assert.ok(post, slug);
    assert.equal(post.frontMatter.date, date, slug);
    assert.equal(post.frontMatter.updated, "2026-12-31T00:00:00.000Z", slug);
    assert.ok(
      post.html.length >= length * 0.85,
      `${slug}: ${post.html.length} of ${length} original characters`,
    );
    assert.ok(post.frontMatter.image, `${slug}: original picture missing`);
    assert.ok(
      post.frontMatter.imageAlt,
      `${slug}: original picture alt missing`,
    );
    assert.ok(post.frontMatter.tags?.length, `${slug}: original tags missing`);
    assert.equal(
      summaries.filter((item) => item.slug === slug).length,
      1,
      slug,
    );
  }
});

test("restored posts contain no retired HyperWhisper price, tier, platform, or streaming claim", async () => {
  rows = [];
  for (const { slug } of restoredOriginals) {
    const post = await blog.getBlogPost(slug);
    assert.ok(post, slug);
    const text = [
      post.frontMatter.title,
      post.frontMatter.description,
      post.html,
    ].join(" ");
    assert.doesNotMatch(
      text,
      /\$39|5\s*min(?:utes)?\s*(?:\/|per |a )day|Pro users|Pro licen[cs]e|license key validation|Windows \(beta\)|native C\+\+|sub-700ms/i,
      slug,
    );
    assert.doesNotMatch(
      post.html,
      /HyperWhisper.{0,220}(?:words (?:appear|type|flow)|streaming mode).{0,80}(?:as you speak|while you speak)/i,
      slug,
    );
    assert.match(post.html, /<h2>/, slug);
    if (slug !== "audio-file-transcription")
      assert.match(post.html, /role="region"[^>]*>\s*<table/, slug);
  }
});

test("pricing posts describe free local use and the actual Cloud checkout", async () => {
  rows = pricingPosts.map((slug) =>
    stored(slug, "2026-01-01", "<p>$39 Pro license. 5 min/day.</p>"),
  );
  const summaries = await blog.getBlogPosts();
  for (const slug of pricingPosts) {
    const post = await blog.getBlogPost(slug);
    assert.ok(post, slug);
    assert.deepEqual(
      summaries
        .filter((item) => item.slug === slug)
        .map((item) => item.frontMatter),
      [post.frontMatter],
    );
    assert.match(post.html, /free and open source/i, slug);
    assert.match(post.html, /unlimited local transcription/i, slug);
    assert.match(
      post.html,
      new RegExp(
        `Cloud credits (?:from|start at) \\$${MIN_CREDIT_DOLLARS}`,
        "i",
      ),
      slug,
    );
    assert.match(
      post.html,
      new RegExp(`${CREDIT_FEE_RATE * 100}% processing fee`),
      slug,
    );
  }
});

test("desktop comparisons and file transcription cover all three platforms", async () => {
  const slugs = [...comparisons, "audio-file-transcription"];
  rows = slugs.map((slug) =>
    stored(slug, "2026-01-01", "<p>macOS and Windows (beta), native C++</p>"),
  );
  for (const slug of slugs) {
    const post = await blog.getBlogPost(slug);
    assert.ok(post, slug);
    assert.match(post.html, /macOS, Windows, and Linux/, slug);
    assert.doesNotMatch(post.html, /C\+\+|Windows \(beta\)/i, slug);
    if (slug === "hyperwhisper-vs-macwhisper") {
      assert.match(post.html, /<th>HyperWhisper<\/th>/);
      assert.match(post.html, /<th>MacWhisper<\/th>/);
      assert.match(
        post.html,
        /Swift on Mac, \.NET\/WPF on Windows, and \.NET\/Avalonia on Linux/,
      );
    }
  }
});

test("the restored code comparisons list once and sort by original publication date", async () => {
  rows = [stored("newer", "2026-12-02"), stored("older", "2026-01-01")];
  const posts = await blog.getBlogPosts();
  for (const { slug, date } of restoredOriginals) {
    const matches = posts.filter((post) => post.slug === slug);
    assert.equal(matches.length, 1, slug);
    assert.equal(matches[0].frontMatter.date, date, slug);
  }
  for (let i = 1; i < posts.length; i++) {
    assert.ok(
      Date.parse(posts[i - 1].frontMatter.date) >=
        Date.parse(posts[i].frontMatter.date),
      `${posts[i - 1].slug} before ${posts[i].slug}`,
    );
  }
});

test("the Spokenly comparison renders with its sources and a scrollable table", async () => {
  rows = [];
  const post = await blog.getBlogPost(SLUG);
  assert.ok(post);
  assert.match(post.frontMatter.title, /HyperWhisper vs Spokenly/);
  assert.match(post.html, /href="https:\/\/spokenly\.app\/pricing"/);
  assert.match(post.html, /October 23, 2026/);
  assert.match(post.html, /\$29/);
  // The same body rewrite a stored post gets (#919): tables scroll on mobile.
  assert.match(post.html, /role="region"[^>]*>\s*<table/);
});

test("the Spokenly comparison is in the sitemap once", async () => {
  rows = [];
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === URL_).length, 1);
});

test("a code post replaces a stored row with the same slug", async () => {
  rows = [stored(FREE_SLUG, "2026-05-13", "<p>From Outrank</p>")];
  const posts = await blog.getBlogPosts();
  assert.equal(posts.filter((post) => post.slug === FREE_SLUG).length, 1);
  const post = await blog.getBlogPost(FREE_SLUG);
  assert.ok(post);
  assert.match(post.frontMatter.title, /Free Speech to Text App/);
  assert.doesNotMatch(post.html, /From Outrank/);
});

test("the Handy and FluidVoice comparison answers Windows/Linux queries and cites sources", async () => {
  rows = [stored(THREE_WAY_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(THREE_WAY_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `FluidVoice vs Handy vs HyperWhisper (${YEAR})`,
  );
  assert.match(post.frontMatter.description, /FluidVoice run on Windows or Linux/i);
  assertSeoPost(post);
  assert.match(post.html, /href="https:\/\/github\.com\/cjpais\/Handy"/);
  assert.match(post.html, /href="https:\/\/github\.com\/altic-dev\/FluidVoice"/);
  assert.match(post.html, /December 1, 2026/);
  assert.match(post.html, /Is FluidVoice available on Windows or Linux/);
  assert.match(post.html, /Handy vs FluidVoice/);
  assert.match(post.html, /early beta/i);
  assert.match(post.html, /Windows is in beta/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.doesNotMatch(post.html, /From Outrank/);
});

test("the Handy and FluidVoice comparison is in the sitemap once", async () => {
  rows = [];
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === THREE_WAY_URL).length, 1);
});

test("the Windows dictation post answers Win+H vs Dragon and stays in the sitemap", async () => {
  rows = [stored(WINDOWS_SLUG, "2026-05-26", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(WINDOWS_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Best Dictation Software for Windows 11 & 10 (${YEAR})`,
  );
  assert.match(post.frontMatter.title, /Best Dictation Software for Windows/i);
  assert.match(post.frontMatter.description, /Best dictation software for Windows/i);
  assert.match(post.frontMatter.description, /Dragon/);
  assert.match(post.frontMatter.description, /DirectML/);
  assert.ok(post.frontMatter.title.length <= 60);
  assert.ok(post.frontMatter.description.length <= 155);
  assert.match(post.html, /Win<\/kbd>\+<kbd>H/);
  assert.match(post.html, /Best dictation software for Windows compared/);
  assert.match(post.html, /On-device \/ offline speech-to-text on Windows/);
  assert.match(post.html, /DirectML/);
  assert.match(post.html, /Voice Access \/ Speech Recognition vs Dragon/);
  assert.match(post.html, /replaced WSR with Voice Access/);
  assert.doesNotMatch(post.html, /Still present as the classic feature/);
  assert.match(post.html, /href="https:\/\/dragon\.nuance\.com\/en-us\/dragon-professional"/);
  assert.match(
    post.html,
    /href="\/en\/blog\/best-dictation-software">best dictation software</,
  );
  assert.match(post.html, /href="\/en\/blog\/mac-voice-dictation-software"/);
  assert.match(post.html, /href="\/en\/blog\/hyperwhisper-vs-superwhisper"/);
  assert.match(post.html, /href="\/en\/blog\/hyperwhisper-vs-voiceink"/);
  assert.match(post.html, /href="\/en\/download\?platform=windows"/);
  assert.match(post.html, /href="\/docs\/models"/);
  assert.match(post.html, /<h2>FAQ<\/h2>/);
  assert.match(post.html, /role="region"[^>]*>\s*<table/);
  assert.doesNotMatch(post.html, /\$39|5 min|99%/);
  assert.doesNotMatch(post.html, /From Outrank/);
  rows = [];
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === WINDOWS_URL).length, 1);
});

test("the free speech-to-text post targets voice-to-text queries and stays in the sitemap", async () => {
  rows = [];
  const post = await blog.getBlogPost(FREE_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Free Speech to Text App (${YEAR}): Phone and Desktop`,
  );
  assert.ok(post.frontMatter.title.length <= 60);
  assert.ok(post.frontMatter.description.length <= 155);
  assert.match(post.frontMatter.description, /iPhone|phone/i);
  assert.match(post.html, /voice to text/i);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/docs\/models"/);
  assert.match(post.html, /href="\/en\/blog\/free-speech-to-text-software"/);
  assert.match(post.html, /href="\/en\/blog\/best-voice-to-text-app"/);
  assert.match(post.html, /href="\/en\/blog\/best-dictation-software-for-windows"/);
  assert.match(post.html, /href="\/en\/blog\/best-dictation-software"/);
  assert.match(post.html, /href="\/en\/blog\/mac-voice-dictation-software"/);
  assert.match(post.html, /<h2>FAQ<\/h2>/);
  assert.match(post.html, /role="region"[^>]*>\s*<table/);
  assert.doesNotMatch(post.html, /\$39|5 min|99%/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === FREE_URL).length, 1);
});

function assertSeoPost(
  post: NonNullable<Awaited<ReturnType<typeof blog.getBlogPost>>>,
) {
  assert.ok(post.frontMatter.title.length <= 60, post.frontMatter.title);
  assert.ok(
    post.frontMatter.description.length <= 155,
    post.frontMatter.description,
  );
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /<h2>FAQ<\/h2>/);
  assert.match(post.html, /role="region"[^>]*>\s*<table/);
  assert.doesNotMatch(post.html, /5 min(?:utes)?(?: of cloud| a day| per day|\/day)/i);
  assert.doesNotMatch(post.html, /99%/);
  assert.doesNotMatch(
    post.html,
    /(?:Pro license is a one-time \$39|\$39 one-time \(lifetime\)|5 minutes\/day)/i,
  );
}

test("the umbrella dictation post is the canonical head-term page", async () => {
  rows = [stored(UMBRELLA_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(UMBRELLA_SLUG);
  assert.ok(post);
  assert.equal(post.frontMatter.title, `Best Dictation Software and Apps (${YEAR})`);
  assert.match(post.frontMatter.title, /dictation software/i);
  assert.match(post.frontMatter.title, /apps/i);
  assert.match(post.frontMatter.description, /dictation software/i);
  assert.match(post.frontMatter.description, /dictation apps/i);
  assertSeoPost(post);
  assert.match(post.html, /best dictation app/i);
  assert.match(
    post.html,
    /href="\/en\/blog\/mac-voice-dictation-software">Best dictation software for Mac</,
  );
  assert.match(post.html, /href="\/en\/blog\/best-dictation-software-for-windows"/);
  assert.match(post.html, /href="\/en\/blog\/best-dictation-software-for-writers"/);
  assert.match(post.html, /href="\/en\/blog\/best-dictation-programs"/);
  assert.match(post.html, /href="\/en\/blog\/best-voice-recognition-software"/);
  assert.match(post.html, /href="\/en\/blog\/hyperwhisper-vs-superwhisper"/);
  assert.match(post.html, /href="\/en\/blog\/hyperwhisper-vs-voiceink"/);
  assert.match(post.html, /href="\/en\/blog\/best-voice-to-text-app"/);
  assert.match(post.html, /href="\/en\/blog\/free-speech-to-text-software"/);
  assert.match(post.html, /href="\/en\/blog\/how-to-transcribe-audio-to-text"/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === UMBRELLA_URL).length, 1);
  assert.equal(
    entries.filter((entry) => entry.url.includes(GOOD_SLUG)).length,
    0,
  );
});

test("good-dictation-software is omitted from the list, sitemap, and getBlogPost", async () => {
  rows = [stored(GOOD_SLUG, "2026-06-24", "<p>From Outrank</p>")];
  assert.equal(
    (await blog.getBlogPosts()).filter((post) => post.slug === GOOD_SLUG).length,
    0,
  );
  assert.equal(await blog.getBlogPost(GOOD_SLUG), null);
  const entries = await sitemap();
  assert.equal(
    entries.filter(
      (entry) =>
        entry.url === `https://www.hyperwhisper.com/en/blog/${GOOD_SLUG}`,
    ).length,
    0,
  );
  assert.equal(entries.filter((entry) => entry.url === UMBRELLA_URL).length, 1);
});

test("the Mac dictation post is a comparison, not a how-to-only guide", async () => {
  rows = [stored(MAC_SLUG, "2026-05-15", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(MAC_SLUG);
  assert.ok(post);
  assert.equal(post.frontMatter.title, `Best Dictation Software for Mac (${YEAR})`);
  assert.match(post.frontMatter.title, /Best Dictation Software for Mac/i);
  assert.match(post.frontMatter.description, /Best Dictation Software for Mac/i);
  assert.match(post.frontMatter.description, /best dictation app for Mac/i);
  assertSeoPost(post);
  assert.match(post.html, /Apple Dictation vs third-party/);
  assert.match(
    post.html,
    /href="\/en\/blog\/best-dictation-software">best dictation software</,
  );
  assert.match(post.html, /href="\/en\/blog\/best-dictation-software-for-windows"/);
  assert.match(post.html, /href="\/en\/blog\/hyperwhisper-vs-superwhisper"/);
  assert.match(post.html, /href="\/en\/blog\/hyperwhisper-vs-voiceink"/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === MAC_URL).length, 1);
});

test("the writers post targets writers and points at the umbrella", async () => {
  rows = [stored(WRITERS_SLUG, "2026-06-08", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(WRITERS_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Best Dictation App for Writers (${YEAR})`,
  );
  assert.match(post.frontMatter.title, /writers/i);
  assert.match(post.frontMatter.title, /Best Dictation App/i);
  assert.doesNotMatch(post.frontMatter.title, /Best Dictation Software/i);
  assert.match(post.frontMatter.description, /best dictation software for writers/i);
  assert.match(post.frontMatter.description, /best dictation app for writers/i);
  assert.match(post.frontMatter.description, /Mac, Windows, and Linux/i);
  assertSeoPost(post);
  assert.match(
    post.html,
    /href="\/en\/blog\/best-dictation-software">best dictation software</,
  );
  assert.match(post.html, /best dictation software for writers/i);
  assert.match(post.html, /best dictation app for writers/i);
  assert.match(post.html, /desktop app for Mac, Windows, and Linux/i);
  assert.match(
    post.html,
    /href="\/en\/blog\/mac-voice-dictation-software">best dictation software for Mac</,
  );
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === WRITERS_URL).length, 1);
});

test("the medical Dragon post compares DMO vs alternatives without HIPAA claims", async () => {
  rows = [stored(MEDICAL_DRAGON_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(MEDICAL_DRAGON_SLUG);
  assert.ok(post);
  assert.equal(post.frontMatter.title, `Dragon Medical One vs Alternatives (${YEAR})`);
  assert.match(post.frontMatter.title, /Dragon Medical One vs Alternatives/i);
  assert.match(post.frontMatter.description, /Dragon Medical One vs alternatives/i);
  assert.match(post.frontMatter.description, /HIPAA\/GDPR/);
  assert.match(post.frontMatter.description, /not HIPAA certified/i);
  assertSeoPost(post);
  assert.match(post.html, /Dragon Medical One vs alternatives at a glance/);
  assert.match(post.html, /What is Dragon medical dictation/);
  assert.match(post.html, /Accuracy: what is documented, what is not/);
  assert.match(post.html, /Privacy and on-device processing/);
  assert.match(post.html, /HIPAA and GDPR: only what is true/);
  assert.match(post.html, /Pricing and limitations/);
  assert.match(post.html, /keeps audio on the device/);
  assert.match(post.html, /not HIPAA certified/i);
  assert.match(post.html, /not offered as HIPAA-compliant/i);
  assert.match(post.html, /does not sign a BAA/);
  assert.match(post.html, /not offered as GDPR-certified clinical software/i);
  assert.match(post.html, /Dragon Medical One vs Deepgram/);
  assert.match(post.html, /European hospital/);
  assert.doesNotMatch(post.html, /HIPAA-compliant dictation/i);
  assert.doesNotMatch(post.html, /99% accuracy/);
  assert.match(post.html, /href="https:\/\/www\.microsoft\.com\/en-us\/health-solutions\/clinical-workflow\/dragon-medical-one"/);
  assert.match(post.html, /href="\/en\/blog\/medical-dictation-software-mac"/);
  assert.match(post.html, /href="\/en\/blog\/hipaa-compliant-transcription"/);
  assert.match(
    post.html,
    /href="\/en\/blog\/best-dictation-software">best dictation software</,
  );
  assert.match(post.html, /href="\/en\/download"/);
  assert.doesNotMatch(post.html, /From Outrank/);
});

test("the Mac medical post targets medical dictation software for Mac", async () => {
  rows = [stored(MEDICAL_MAC_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(MEDICAL_MAC_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Best Medical Dictation Software for Mac (${YEAR})`,
  );
  assert.match(post.frontMatter.description, /medical dictation software for Mac/i);
  assertSeoPost(post);
  assert.match(post.html, /not HIPAA-compliant/i);
  assert.match(post.html, /href="\/en\/blog\/medical-dragon-dictation-software"/);
  assert.match(post.html, /href="\/en\/blog\/hipaa-compliant-transcription"/);
  assert.doesNotMatch(post.html, /From Outrank/);
});

test("the voice recognition post is the canonical speech / voice-to-text software page", async () => {
  rows = [stored(VOICE_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(VOICE_SLUG);
  assert.ok(post);
  assert.equal(post.frontMatter.title, `Best Voice Recognition Software (${YEAR})`);
  assert.match(post.frontMatter.description, /speech recognition software/i);
  assert.match(post.frontMatter.description, /voice to text software/i);
  assertSeoPost(post);
  assert.match(post.html, /voice recognition software/i);
  assert.match(post.html, /speech recognition software/i);
  assert.match(post.html, /voice to text software/i);
  assert.match(post.html, /href="\/en\/blog\/best-dictation-software"/);
  assert.match(post.html, /href="\/en\/blog\/hyperwhisper-vs-superwhisper"/);
  assert.match(post.html, /href="\/en\/blog\/best-voice-to-text-app"/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === VOICE_URL).length, 1);
  assert.equal(
    entries.filter((entry) => entry.url === VOICE_TO_TEXT_URL).length,
    1,
  );
});

test("the voice to text app post is a live comparison, not a redirect", async () => {
  rows = [stored(VOICE_TO_TEXT_SLUG, "2026-05-14", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(VOICE_TO_TEXT_SLUG);
  assert.ok(post);
  assert.equal(post.frontMatter.title, `Best Voice to Text App (${YEAR})`);
  assert.match(post.frontMatter.description, /voice to text app/i);
  assertSeoPost(post);
  assert.match(post.html, /HyperWhisper is not a phone app/);
  assert.match(post.html, /href="\/en\/blog\/best-voice-recognition-software"/);
  assert.match(post.html, /href="\/en\/blog\/free-speech-to-text-app"/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === VOICE_TO_TEXT_URL).length, 1);
});

test("the free speech-to-text software post is desktop-only and cross-links the app page", async () => {
  rows = [stored(FREE_SOFTWARE_SLUG, "2026-06-20", "<p>From Outrank $39</p>")];
  const post = await blog.getBlogPost(FREE_SOFTWARE_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    "Free Speech to Text Software: Offline, No Ads",
  );
  assert.match(post.frontMatter.description, /Windows and Mac/i);
  assert.match(post.frontMatter.description, /offline/i);
  assert.match(post.frontMatter.description, /no ads/i);
  assertSeoPost(post);
  assert.match(post.html, /desktop software only/i);
  assert.match(post.html, /href="\/en\/blog\/free-speech-to-text-app"/);
  assert.match(post.html, /href="\/en\/blog\/offline-speech-to-text"/);
  assert.match(
    post.html,
    /href="\/en\/blog\/mac-voice-dictation-software">best dictation software for Mac</,
  );
  assert.match(post.html, /href="\/en\/download"/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === FREE_SOFTWARE_URL).length, 1);
});

test("the iPhone AI apps post matches the head term and names HyperWhisper iOS honestly", async () => {
  rows = [stored(IPHONE_SLUG, "2026-07-07", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(IPHONE_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Best AI Apps for iPhone (${YEAR}): ChatGPT, Claude`,
  );
  assert.match(post.frontMatter.title, /best AI apps for iPhone/i);
  assert.match(post.frontMatter.description, /best AI apps for iPhone/i);
  assertSeoPost(post);
  assert.match(post.html, /voice typing and dictation/i);
  assert.match(post.html, /The <strong>best AI apps for iPhone<\/strong>/);
  assert.match(post.html, /not an iPhone App Store app/i);
  assert.match(post.html, /Best free AI apps for iPhone/);
  assert.match(post.html, /what is the best AI app for iPhone/i);
  assert.match(post.html, /Does HyperWhisper run on iPhone/);
  assert.match(post.html, /No public iPhone app/);
  assert.match(post.html, /Arc Search is no longer an AI app/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(
    post.html,
    /href="\/en\/blog\/best-dictation-software">best dictation software</,
  );
  assert.match(post.html, /href="https:\/\/apps\.apple\.com\/us\/app\/chatgpt\/id6448311069"/);
  assert.doesNotMatch(post.html, /Live Activity/);
  assert.doesNotMatch(post.html, /770 million|100 million users|5\.23 billion/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === IPHONE_URL).length, 1);
});

test("the Spanish speech-to-text post targets dictation and names actual models", async () => {
  rows = [stored(SPANISH_SLUG, "2026-07-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(SPANISH_SLUG);
  assert.ok(post);
  assert.equal(post.frontMatter.title, `Spanish Speech to Text (${YEAR})`);
  assert.match(post.frontMatter.description, /Spanish speech to text/i);
  assert.match(post.frontMatter.description, /speech recognition/i);
  assertSeoPost(post);
  assert.match(post.html, /Spanish speech to text/i);
  assert.match(post.html, /Parakeet V3/);
  assert.match(post.html, /Nemotron Latin/);
  assert.match(post.html, /ElevenLabs Scribe v2/);
  assert.match(post.html, /iPhone/);
  assert.match(post.html, /Windows/);
  assert.match(post.html, /href="\/docs\/models"/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.doesNotMatch(post.html, /580 million|94%|78%/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === SPANISH_URL).length, 1);
});

test("the transcribe how-to answers the query in the intro and cites file-import docs", async () => {
  rows = [stored(TRANSCRIBE_SLUG, "2026-05-17", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(TRANSCRIBE_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    "How to Transcribe Audio to Text (Free, Local)",
  );
  assert.match(post.frontMatter.title, /How to Transcribe Audio to Text/i);
  assert.match(post.frontMatter.description, /how to transcribe audio to text/i);
  assertSeoPost(post);
  assert.match(post.html, /How to transcribe audio to text/);
  assert.match(post.html, /Transcribe File/);
  assert.match(post.html, /href="\/docs\/file-transcription"/);
  assert.match(post.html, /\.wav/);
  assert.match(post.html, /macOS does not support WebM/i);
  assert.match(post.html, /Linux accepts/);
  assert.match(post.html, /\.webm/);
  assert.match(post.html, /extract the audio first/i);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === TRANSCRIBE_URL).length, 1);
});

test("the Superwhisper vs post titles a Superwhisper alternative", async () => {
  rows = [stored(SUPERWHISPER_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(SUPERWHISPER_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    "Superwhisper Alternative for Windows, Mac, Linux",
  );
  assert.match(post.frontMatter.description, /Superwhisper alternative/i);
  assertSeoPost(post);
  assert.match(post.html, /href="https:\/\/superwhisper\.com\/docs\/billing\/plans"/);
  assert.match(post.html, /href="https:\/\/superwhisper\.com\/linux"/);
  assert.match(post.html, /\$249\.99/);
  assert.match(post.html, /superwhisper windows/i);
  assert.match(post.html, /is Superwhisper good for privacy/i);
  assert.match(post.html, /href="\/en\/linux"/);
  assert.match(post.html, /href="\/en\/blog\/hyperwhisper-vs-wispr-flow"/);
  assert.match(post.html, /href="\/en\/blog\/hyperwhisper-vs-handy-vs-fluidvoice"/);
  assert.doesNotMatch(post.html, /desktop-only/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(
    entries.filter(
      (entry) =>
        entry.url === `https://www.hyperwhisper.com/en/blog/${SUPERWHISPER_SLUG}`,
    ).length,
    1,
  );
});

test("the Wispr Flow vs post titles a Wispr Flow alternative and cross-links Linux", async () => {
  rows = [stored(WISPR_FLOW_SLUG, "2026-01-01", "<p>From Outrank $39 99%</p>")];
  const post = await blog.getBlogPost(WISPR_FLOW_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    "Wispr Flow Alternative: Linux, Privacy, Pricing",
  );
  assert.match(post.frontMatter.description, /Wispr Flow alternative/i);
  assertSeoPost(post);
  assert.match(post.html, /Does Wispr Flow work on Linux/);
  assert.match(post.html, /href="https:\/\/wisprflow\.ai\/downloads"/);
  assert.match(post.html, /href="https:\/\/wisprflow\.ai\/pricing"/);
  assert.match(post.html, /\$144/);
  assert.match(post.html, /href="\/en\/linux"/);
  assert.match(post.html, /href="\/en\/blog\/hyperwhisper-vs-superwhisper"/);
  assert.doesNotMatch(post.html, /97\.2%/);
  assert.doesNotMatch(post.html, /800MB|800 MB/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(
    entries.filter(
      (entry) =>
        entry.url === `https://www.hyperwhisper.com/en/blog/${WISPR_FLOW_SLUG}`,
    ).length,
    1,
  );
});

test("the Aqua Voice vs post replaces Outrank copy and cites Aqua's own pages", async () => {
  rows = [
    stored(AQUA_SLUG, "2026-02-14", "<p>From Outrank $39 5 minutes/day 99%</p>"),
  ];
  const post = await blog.getBlogPost(AQUA_SLUG);
  assert.ok(post);
  assert.equal(post.frontMatter.title, "HyperWhisper vs Aqua Voice: Local vs Cloud");
  assert.match(post.frontMatter.description, /HyperWhisper vs Aqua Voice/i);
  assert.match(post.frontMatter.description, /\$10\/month/i);
  assertSeoPost(post);
  assert.match(post.html, /Does Aqua Voice work offline/);
  assert.match(post.html, /href="https:\/\/aquavoice\.com\/pricing"/);
  assert.match(post.html, /href="https:\/\/aquavoice\.com\/download"/);
  assert.match(post.html, /no offline mode/);
  assert.match(post.html, /2,000 words/);
  assert.match(post.html, /href="\/en\/linux"/);
  assert.match(post.html, /href="\/en\/blog\/hyperwhisper-vs-wispr-flow"/);
  assert.doesNotMatch(post.html, /From Outrank/);
  assert.doesNotMatch(post.html, /5 minutes\/day/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === AQUA_URL).length, 1);
});

test("the HIPAA transcription post targets compliance queries without claiming a BAA", async () => {
  rows = [stored(HIPAA_SLUG, "2026-05-31", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(HIPAA_SLUG);
  assert.ok(post);
  assert.equal(post.frontMatter.title, `HIPAA Compliant Transcription (${YEAR})`);
  assert.match(post.frontMatter.description, /HIPAA-compliant transcription/i);
  assert.match(post.frontMatter.description, /not HIPAA certified/i);
  assertSeoPost(post);
  assert.match(post.html, /HIPAA-compliant dictation software/);
  assert.match(post.html, /HIPAA-compliant AI transcription/);
  assert.match(post.html, /HIPAA-compliant speech to text/);
  assert.match(post.html, /HIPAA-compliant medical transcription/);
  assert.match(post.html, /On-device \/ local transcription as a privacy approach/);
  assert.match(post.html, /not offered as HIPAA-compliant/);
  assert.match(post.html, /does not sign a BAA/);
  assert.match(post.html, /href="\/en\/blog\/medical-dictation-examples"/);
  assert.match(post.html, /href="\/en\/blog\/medical-dragon-dictation-software"/);
  assert.match(post.html, /href="\/docs\/data-privacy"/);
  assert.match(post.html, /href="\/en\/legal\/privacy-policy"/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === HIPAA_URL).length, 1);
});

test("the VoiceInk vs post titles a VoiceInk alternative", async () => {
  rows = [stored(VOICEINK_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(VOICEINK_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    "VoiceInk Alternative: HyperWhisper vs VoiceInk",
  );
  assert.match(post.frontMatter.description, /VoiceInk alternative/i);
  assertSeoPost(post);
  assert.match(post.html, /href="https:\/\/tryvoiceink\.com\/pricing"/);
  assert.match(post.html, /macOS 15/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(
    entries.filter(
      (entry) =>
        entry.url === `https://www.hyperwhisper.com/en/blog/${VOICEINK_SLUG}`,
    ).length,
    1,
  );
});

test("the programs post targets any-app AI dictation and points at the umbrella", async () => {
  rows = [stored(PROGRAMS_SLUG, "2026-06-21", "<p>From Outrank $39 98%</p>")];
  const post = await blog.getBlogPost(PROGRAMS_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Best Dictation Programs (${YEAR}): Any App, Local`,
  );
  assert.doesNotMatch(post.frontMatter.title, /10 Best Dictation Programs/i);
  assert.doesNotMatch(post.frontMatter.title, /Best Dictation Software/i);
  assert.match(post.frontMatter.description, /any app/i);
  assert.match(post.frontMatter.description, /local/i);
  assertSeoPost(post);
  assert.match(post.html, /AI dictation programs/i);
  assert.match(post.html, /Works in any app/);
  assert.match(
    post.html,
    /href="\/en\/blog\/best-dictation-software">best dictation software</,
  );
  assert.match(post.html, /Looking for the/);
  assert.match(post.html, /href="\/en\/blog\/mac-voice-dictation-software"/);
  assert.match(
    post.html,
    /href="\/en\/blog\/mac-voice-dictation-software">best dictation app for Mac</,
  );
  assert.match(post.html, /href="\/en\/blog\/best-dictation-software-for-windows"/);
  assert.match(post.html, /href="\/docs\/models"/);
  assert.doesNotMatch(post.html, /98%/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === PROGRAMS_URL).length, 1);
});

test("the voicemail post answers Android and iPhone transcription without an App Store claim", async () => {
  rows = [stored(VOICEMAIL_SLUG, "2026-06-30", "<p>From Outrank 61.92% 99%+</p>")];
  const post = await blog.getBlogPost(VOICEMAIL_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Voicemail to Text on Android and iPhone (${YEAR})`,
  );
  assert.match(post.frontMatter.title, /^Voicemail to Text on Android/i);
  assert.match(post.frontMatter.description, /voicemail to text on Android and iPhone/i);
  assert.match(post.frontMatter.description, /Live Voicemail/);
  assert.match(post.frontMatter.description, /not an App Store app/i);
  assertSeoPost(post);
  assert.match(post.html, /Voicemail to text on Android and iPhone/i);
  assert.match(post.html, /Live Voicemail/);
  assert.match(post.html, /Android voicemail to text/i);
  assert.match(post.html, /app to transcribe voicemail/i);
  assert.match(post.html, /Visual voicemail/);
  assert.match(post.html, /Voicemail transcription/);
  assert.match(post.html, /Direct voicemail/);
  assert.match(post.html, /Premium Visual Voicemail/);
  assert.match(post.html, /AT&amp;T Visual Voicemail/);
  assert.match(post.html, /not on the App Store/i);
  assert.match(post.html, /not an Android app/i);
  assert.match(post.html, /Transcribe File/);
  assert.match(
    post.html,
    /href="https:\/\/support\.apple\.com\/guide\/iphone\/set-up-voicemail-iph3c99490e\/ios"/,
  );
  assert.match(
    post.html,
    /href="https:\/\/support\.google\.com\/phoneapp\/answer\/2811844"/,
  );
  assert.match(
    post.html,
    /href="https:\/\/www\.samsung\.com\/us\/support\/answer\/ANS10012974\/"/,
  );
  assert.match(post.html, /href="\/docs\/file-transcription"/);
  assert.match(post.html, /href="\/en\/blog\/how-to-transcribe-audio-to-text"/);
  assert.doesNotMatch(post.html, /The iOS app transcribes/);
  assert.doesNotMatch(post.html, /61\.92%|11\.84%/);
  assert.doesNotMatch(post.html, /\$2\.99|\$1\.99/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === VOICEMAIL_URL).length, 1);
});

test("the Whisper TTS post answers that Whisper is speech-to-text, not TTS", async () => {
  rows = [
    stored(WHISPER_TTS_SLUG, "2026-05-10", "<p>From Outrank 70% Whisper TTS</p>"),
  ];
  const post = await blog.getBlogPost(WHISPER_TTS_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    "Whisper TTS: Speech-to-Text, Not TTS",
  );
  assert.match(post.frontMatter.title, /^Whisper TTS/);
  assert.match(post.frontMatter.description, /speech-to-text, not TTS/i);
  assert.match(post.frontMatter.description, /OpenAI TTS/);
  assertSeoPost(post);
  assert.match(post.html, /Whisper TTS/);
  assert.match(post.html, /speech-to-text/);
  assert.match(post.html, /does not speak/i);
  assert.match(post.html, /How to use Whisper/);
  assert.match(post.html, /How does Whisper work/);
  assert.match(post.html, /openai-whisper/);
  assert.match(post.html, /encoder-decoder/);
  assert.match(post.html, /680,000 hours/);
  assert.match(post.html, /<code>marin<\/code>/);
  assert.match(post.html, /href="https:\/\/openai\.com\/index\/whisper\/"/);
  assert.match(
    post.html,
    /href="https:\/\/developers\.openai\.com\/api\/docs\/guides\/text-to-speech"/,
  );
  assert.match(post.html, /href="https:\/\/github\.com\/OHF-Voice\/piper1-gpl"/);
  assert.match(post.html, /href="https:\/\/github\.com\/idiap\/coqui-ai-TTS"/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/docs\/models"/);
  assert.match(post.html, /not a TTS app/i);
  assert.doesNotMatch(post.html, /70%/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === WHISPER_TTS_URL).length, 1);
});

test("the speaker diarization post matches both spellings and does not claim HyperWhisper speaker labels", async () => {
  rows = [
    stored(DIARIZATION_SLUG, "2026-07-17", "<p>From Outrank 11% DER 99%</p>"),
  ];
  const post = await blog.getBlogPost(DIARIZATION_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    "Speaker Diarization (Diarisation): Who Spoke When",
  );
  assert.match(post.frontMatter.title, /Diarization \(Diarisation\)/);
  assert.match(post.frontMatter.description, /diarization \(diarisation\)/i);
  assert.match(post.frontMatter.description, /pyannote/i);
  assertSeoPost(post);
  assert.match(post.html, /speaker diarization/i);
  assert.match(post.html, /speaker diarisation/i);
  assert.match(post.html, /who spoke when/i);
  assert.match(post.html, /Speaker diarization models/i);
  assert.match(post.html, /href="https:\/\/github\.com\/pyannote\/pyannote-audio"/);
  assert.match(
    post.html,
    /href="https:\/\/docs\.nvidia\.com\/nemo-framework\/user-guide\/latest\/nemotoolkit\/asr\/speaker_diarization\/intro\.html"/,
  );
  assert.match(
    post.html,
    /href="https:\/\/cloud\.google\.com\/speech-to-text\/v2\/docs\/multiple-voices"/,
  );
  assert.match(
    post.html,
    /href="https:\/\/docs\.aws\.amazon\.com\/transcribe\/latest\/dg\/diarization\.html"/,
  );
  assert.match(
    post.html,
    /href="https:\/\/developers\.deepgram\.com\/docs\/diarization"/,
  );
  assert.match(post.html, /Perfect diarization/i);
  assert.match(post.html, /Does HyperWhisper do speaker diarization/);
  assert.match(post.html, /does <strong>not<\/strong> attach speaker labels/i);
  assert.match(post.html, /does <strong>not<\/strong> request those fields/);
  assert.match(post.html, /href="\/en\/blog\/speaker-identification"/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/docs\/file-transcription"/);
  assert.doesNotMatch(post.html, /11%/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === DIARIZATION_URL).length, 1);
});

test("the speech-to-text accuracy post answers WER first and the GSC question headings", async () => {
  rows = [
    stored(ACCURACY_SLUG, "2026-05-20", "<p>From Outrank 2.9 15.3 99%</p>"),
  ];
  const post = await blog.getBlogPost(ACCURACY_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    "Speech to Text Accuracy: Measure and Improve WER",
  );
  assert.match(post.frontMatter.title, /Speech to Text Accuracy/i);
  assert.match(post.frontMatter.title, /WER/);
  assert.match(post.frontMatter.description, /Word Error Rate/i);
  assert.match(post.frontMatter.description, /speech recognition accuracy/i);
  assertSeoPost(post);
  assert.match(post.html, /How is speech-to-text accuracy measured/);
  assert.match(post.html, /WER = \(S \+ D \+ I\) \/ N/);
  assert.match(post.html, /href="https:\/\/en\.wikipedia\.org\/wiki\/Word_error_rate"/);
  assert.match(
    post.html,
    /href="https:\/\/github\.com\/huggingface\/evaluate\/blob\/main\/metrics\/wer\/README\.md"/,
  );
  assert.match(post.html, /How to improve speech-to-text accuracy for noisy audio/);
  assert.match(post.html, /What equipment improves speech-to-text accuracy/);
  assert.match(post.html, /What factors affect speech to text accuracy/);
  assert.match(
    post.html,
    /How do I evaluate a clinical speech-to-text API for accuracy/,
  );
  assert.match(post.html, /not offered as HIPAA-compliant/i);
  assert.match(post.html, /does not sign a BAA/i);
  assert.match(post.html, /does not publish a HyperWhisper WER/i);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/docs\/vocabulary"/);
  assert.match(post.html, /href="\/en\/blog\/speaker-diarization"/);
  assert.doesNotMatch(post.html, /2\.9|15\.3/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === ACCURACY_URL).length, 1);
});

test("the Mac dictation-not-working post is a troubleshooting guide and stays in the sitemap", async () => {
  rows = [stored(DICTATION_BROKEN_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(DICTATION_BROKEN_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Dictation Not Working on Mac? Checklist (${YEAR})`,
  );
  assert.match(post.frontMatter.title, /Dictation Not Working on Mac/i);
  assert.match(post.frontMatter.description, /dictation not working on Mac/i);
  assert.match(post.frontMatter.description, /corespeechd/i);
  assertSeoPost(post);
  assert.match(post.html, /Quick checklist/);
  assert.match(post.html, /Microphone input and permissions/);
  assert.match(post.html, /Fn, Globe, and shortcut conflicts/);
  assert.match(post.html, /Toggle Dictation and download language packs/);
  assert.match(post.html, /Reset corespeechd \/ SpeechRecognitionCore/);
  assert.match(post.html, /killall corespeechd/);
  assert.match(post.html, /Voice Control/);
  assert.match(post.html, /30 seconds of silence/);
  assert.match(post.html, /Network and Apple server dictation/);
  assert.match(post.html, /Whisper/);
  assert.match(post.html, /Parakeet/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/docs\/models"/);
  assert.match(post.html, /href="\/docs\/vocabulary"/);
  assert.match(post.html, /href="\/en\/blog\/how-to-use-dictation-on-a-mac"/);
  assert.match(post.html, /href="\/en\/blog\/mac-voice-dictation-software"/);
  assert.match(
    post.html,
    /href="\/en\/blog\/mac-voice-dictation-software">best dictation app for Mac</,
  );
  assert.match(post.html, /href="\/en\/blog\/best-dictation-software"/);
  assert.match(
    post.html,
    /href="https:\/\/support\.apple\.com\/guide\/mac-help\/use-dictation-mh40584\/mac"/,
  );
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(
    entries.filter((entry) => entry.url === DICTATION_BROKEN_URL).length,
    1,
  );
  assert.equal(
    entries.filter((entry) => entry.url.includes(DICTATION_MAC_DUP_SLUG))
      .length,
    0,
  );
});

test("dictation-mac-not-working is omitted from the list, sitemap, and getBlogPost", async () => {
  rows = [stored(DICTATION_MAC_DUP_SLUG, "2026-06-24", "<p>From Outrank</p>")];
  assert.equal(
    (await blog.getBlogPosts()).filter(
      (post) => post.slug === DICTATION_MAC_DUP_SLUG,
    ).length,
    0,
  );
  assert.equal(await blog.getBlogPost(DICTATION_MAC_DUP_SLUG), null);
  const entries = await sitemap();
  assert.equal(
    entries.filter(
      (entry) =>
        entry.url ===
        `https://www.hyperwhisper.com/en/blog/${DICTATION_MAC_DUP_SLUG}`,
    ).length,
    0,
  );
  assert.equal(
    entries.filter((entry) => entry.url === DICTATION_BROKEN_URL).length,
    1,
  );
});

test("the how-to-use-dictation-on-a-mac post is a setup guide with Apple limits", async () => {
  rows = [stored(HOW_TO_DICTATION_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(HOW_TO_DICTATION_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `How to Use Dictation on a Mac (${YEAR})`,
  );
  assert.match(post.frontMatter.title, /How to Use Dictation on a Mac/i);
  assert.match(post.frontMatter.description, /How to use dictation on a Mac/i);
  assert.match(post.frontMatter.description, /voice type/i);
  assertSeoPost(post);
  assert.match(post.html, /Turn on Apple Dictation/);
  assert.match(post.html, /System Settings/);
  assert.match(post.html, /Keyboard/);
  assert.match(post.html, /Punctuation and formatting commands/);
  assert.match(post.html, /new paragraph/);
  assert.match(post.html, /Offline vs online dictation on Apple Silicon/);
  assert.match(post.html, /Honest limits of built-in Apple Dictation/);
  assert.match(post.html, /custom vocabulary/i);
  assert.match(post.html, /Whisper or Parakeet/);
  assert.match(post.html, /LLM cleanup/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(
    post.html,
    /href="\/en\/blog\/mac-voice-dictation-software">best dictation software for Mac</,
  );
  assert.equal(
    (post.html.match(/href="\/en\/blog\/mac-voice-dictation-software"/g) ?? [])
      .length,
    1,
  );
  assert.match(post.html, /href="\/en\/blog\/dictation-not-working-on-mac"/);
  assert.match(
    post.html,
    /href="https:\/\/support\.apple\.com\/guide\/mac-help\/use-dictation-mh40584\/mac"/,
  );
  assert.match(
    post.html,
    /href="https:\/\/support\.apple\.com\/guide\/mac-help\/commands-for-dictating-text-mh40695\/mac"/,
  );
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(
    entries.filter((entry) => entry.url === HOW_TO_DICTATION_URL).length,
    1,
  );
});

test("the medical voice recognition post is on-device vs cloud without HIPAA claims", async () => {
  rows = [stored(MEDICAL_VOICE_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(MEDICAL_VOICE_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Medical Voice Recognition: Private, Offline Options (${YEAR})`,
  );
  assert.match(post.frontMatter.title, /Medical Voice Recognition/i);
  assert.match(post.frontMatter.description, /medical voice recognition/i);
  assert.match(post.frontMatter.description, /not HIPAA-compliant/i);
  assertSeoPost(post);
  assert.match(post.html, /medical speech recognition/i);
  assert.match(post.html, /voice recognition healthcare/i);
  assert.match(post.html, /healthcare speech recognition/i);
  assert.match(post.html, /on-device speech recognition for healthcare/i);
  assert.match(post.html, /Local on-device vs cloud vs BYOK/);
  assert.match(post.html, /not offered as HIPAA-compliant/i);
  assert.match(post.html, /does not sign a BAA/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/en\/blog\/hipaa-compliant-transcription"/);
  assert.match(post.html, /href="\/en\/blog\/medical-dictation-examples"/);
  assert.match(post.html, /href="\/en\/blog\/medical-dragon-dictation-software"/);
  assert.match(post.html, /href="\/docs\/data-privacy"/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(
    entries.filter((entry) => entry.url === MEDICAL_VOICE_URL).length,
    1,
  );
  assert.equal(
    entries.filter((entry) => entry.url.includes(MEDICAL_VOICE_DUP_SLUG))
      .length,
    0,
  );
});

test("medical-voice-recognition-software is omitted from the list, sitemap, and getBlogPost", async () => {
  rows = [stored(MEDICAL_VOICE_DUP_SLUG, "2026-06-24", "<p>From Outrank</p>")];
  assert.equal(
    (await blog.getBlogPosts()).filter(
      (post) => post.slug === MEDICAL_VOICE_DUP_SLUG,
    ).length,
    0,
  );
  assert.equal(await blog.getBlogPost(MEDICAL_VOICE_DUP_SLUG), null);
  const entries = await sitemap();
  assert.equal(
    entries.filter(
      (entry) =>
        entry.url ===
        `https://www.hyperwhisper.com/en/blog/${MEDICAL_VOICE_DUP_SLUG}`,
    ).length,
    0,
  );
  assert.equal(
    entries.filter((entry) => entry.url === MEDICAL_VOICE_URL).length,
    1,
  );
});

test("the dictate-in-gmail post is a how-to with OS vs extension vs local options", async () => {
  rows = [stored(GMAIL_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(GMAIL_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `How to Dictate in Gmail on Mac, Windows & Linux (${YEAR})`,
  );
  assert.match(post.frontMatter.title, /Dictate in Gmail/i);
  assert.match(post.frontMatter.description, /Dictate in Gmail/i);
  assert.match(post.frontMatter.description, /Mac, Windows, and Linux/i);
  assertSeoPost(post);
  assert.match(post.html, /no native desktop dictation button/i);
  assert.match(post.html, /Chrome extensions that request Gmail tab/);
  assert.match(post.html, /mail\.google\.com/);
  assert.match(post.html, /Talk to type/);
  assert.match(post.html, /Win<\/kbd>\+<kbd>H/);
  assert.match(post.html, /offline desktop dictation/i);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/en\/blog\/how-to-use-dictation-on-a-mac"/);
  assert.match(post.html, /href="\/en\/blog\/best-dictation-software-for-windows"/);
  assert.match(post.html, /href="\/en\/blog\/offline-speech-to-text"/);
  assert.match(
    post.html,
    /href="https:\/\/support\.google\.com\/docs\/answer\/4492226"/,
  );
  assert.match(
    post.html,
    /href="https:\/\/support\.google\.com\/chrome\/answer\/18479367"/,
  );
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === GMAIL_URL).length, 1);
});

test("the medical dictation examples post leads with fictional templates", async () => {
  rows = [stored(MEDICAL_EXAMPLES_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(MEDICAL_EXAMPLES_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Medical Dictation Examples: SOAP Notes & Letters (${YEAR})`,
  );
  assert.match(post.frontMatter.title, /Medical Dictation Examples/i);
  assert.match(post.frontMatter.description, /medical dictation examples/i);
  assert.match(post.frontMatter.description, /SOAP/i);
  assertSeoPost(post);
  assert.match(post.html, /sample \/ fictional/i);
  assert.match(post.html, /SOAP note/);
  assert.match(post.html, /Consultation letter/);
  assert.match(post.html, /Imaging \/ radiology summary/);
  assert.match(post.html, /Discharge summary/);
  assert.match(post.html, /Spoken punctuation and formatting tips/);
  assert.match(post.html, /new line/);
  assert.match(post.html, /new paragraph/);
  assert.match(post.html, /post-processing off/);
  assert.match(post.html, /href="\/docs\/voice-commands"/);
  assert.match(post.html, /Apple Dictation \(Mac only\)/);
  assert.match(post.html, /not deterministic HyperWhisper commands/);
  assert.match(
    post.html,
    /href="https:\/\/support\.apple\.com\/guide\/mac-help\/commands-for-dictating-text-mh40695\/mac"/,
  );
  assert.doesNotMatch(
    post.html,
    /good speaking habit in any recognizer, including HyperWhisper/,
  );
  assert.match(post.html, /not offered as HIPAA-compliant/i);
  assert.match(post.html, /does not sign a BAA/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/en\/blog\/medical-voice-recognition"/);
  assert.match(post.html, /href="\/en\/blog\/hipaa-compliant-transcription"/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(
    entries.filter((entry) => entry.url === MEDICAL_EXAMPLES_URL).length,
    1,
  );
});

test("the most accurate dictation software post is a 2026 accuracy guide without fake WER", async () => {
  rows = [stored(MOST_ACCURATE_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(MOST_ACCURATE_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Most Accurate Dictation Software (${YEAR})`,
  );
  assert.match(post.frontMatter.title, /Most Accurate Dictation Software/i);
  assert.match(post.frontMatter.description, /most accurate dictation software/i);
  assert.match(post.frontMatter.description, /custom vocabulary/i);
  assertSeoPost(post);
  assert.match(post.html, /accurate dictation software/i);
  assert.match(post.html, /technical vocabulary/i);
  assert.match(post.html, /custom vocabulary and names/i);
  assert.match(post.html, /What actually determines dictation accuracy/);
  assert.match(post.html, /Model selection: on-device local vs cloud/);
  assert.match(post.html, /ElevenLabs Scribe v2/);
  assert.match(post.html, /Whisper Large v3/);
  assert.match(post.html, /Parakeet/);
  assert.match(post.html, /Nemotron 3\.5/);
  assert.match(post.html, /Text replacements/);
  assert.match(post.html, /Post-processing modes/);
  assert.match(post.html, /Microphone and VAD/);
  assert.match(post.html, /6–12 inches/);
  assert.match(post.html, /does not publish a product Word Error Rate/);
  assert.match(post.html, /Dragon Professional v16/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/docs\/models"/);
  assert.match(post.html, /href="\/docs\/vocabulary"/);
  assert.match(post.html, /href="\/en\/blog\/best-dictation-software"/);
  assert.match(post.html, /href="\/en\/choosing-a-model"/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(
    entries.filter((entry) => entry.url === MOST_ACCURATE_URL).length,
    1,
  );
});

test("the deposition transcription post distinguishes certified transcripts from private drafts", async () => {
  rows = [stored(DEPOSITION_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(DEPOSITION_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Deposition Transcription: Private Drafts (${YEAR})`,
  );
  assert.match(post.frontMatter.title, /Deposition Transcription/i);
  assert.match(post.frontMatter.description, /deposition transcription/i);
  assert.match(post.frontMatter.description, /on-device/i);
  assertSeoPost(post);
  assert.match(post.html, /speech to text for legal deposition/i);
  assert.match(post.html, /secure way to transcribe sensitive legal depositions/i);
  assert.match(post.html, /transcript of video for legal deposition review/i);
  assert.match(post.html, /Certified court-reporter transcripts vs on-device drafts/);
  assert.match(post.html, /not a court reporter/i);
  assert.match(post.html, /not a certified transcript/i);
  assert.match(post.html, /Keep privileged audio off third-party clouds/);
  assert.match(post.html, /Local audio and video file transcription/);
  assert.match(post.html, /audio extracted on the PC\. Not WebM/);
  assert.doesNotMatch(post.html, /Not yet\. Extract the audio track first/);
  assert.match(post.html, /does <strong>not<\/strong> label speakers/);
  assert.match(post.html, /Custom legal vocabulary/);
  assert.match(post.html, /Proofreading workflow/);
  assert.match(post.html, /not offered as HIPAA-compliant/i);
  assert.match(post.html, /does not sign a BAA/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/en\/blog\/legal-transcription-software"/);
  assert.match(post.html, /href="\/en\/blog\/offline-speech-to-text"/);
  assert.match(post.html, /href="\/docs\/file-transcription"/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === DEPOSITION_URL).length, 1);
});

test("the coding by voice post is a 2026 prompt-dictation guide", async () => {
  rows = [stored(CODING_VOICE_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(CODING_VOICE_SLUG);
  assert.ok(post);
  assert.equal(post.frontMatter.title, `Coding by Voice: Dictate Prompts (${YEAR})`);
  assert.match(post.frontMatter.title, /Coding by Voice/i);
  assert.match(post.frontMatter.description, /coding by voice/i);
  assert.match(post.frontMatter.description, /Cursor/i);
  assertSeoPost(post);
  assert.match(post.html, /voice coding/i);
  assert.match(post.html, /speech to code/i);
  assert.match(post.html, /voice to code/i);
  assert.match(post.html, /how developers work by voice/i);
  assert.match(post.html, /Claude Code/);
  assert.match(post.html, /VS Code/);
  assert.match(post.html, /Natural-language prompts/);
  assert.match(post.html, /Global push-to-talk/);
  assert.match(post.html, /custom vocabulary for repo/i);
  assert.match(post.html, /Code<\/strong> preset/);
  assert.match(post.html, /Local offline models/);
  assert.match(post.html, /proprietary code and prompts stay on the device/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/en\/linux"/);
  assert.match(post.html, /href="\/docs\/models"/);
  assert.match(post.html, /href="\/docs\/vocabulary"/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(
    entries.filter((entry) => entry.url === CODING_VOICE_URL).length,
    1,
  );
});

test("the video transcription software post is a 2026 desktop file guide", async () => {
  rows = [stored(VIDEO_TRANSCRIPTION_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(VIDEO_TRANSCRIPTION_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Video Transcription Software: Local Files (${YEAR})`,
  );
  assert.match(post.frontMatter.title, /Video Transcription Software/i);
  assert.match(post.frontMatter.description, /video transcription software/i);
  assert.match(post.frontMatter.description, /Transcribe video to text/i);
  assertSeoPost(post);
  assert.match(post.html, /transcribe video to text/i);
  assert.match(post.html, /best video transcription software/i);
  assert.match(post.html, /transcribe video offline/i);
  assert.match(post.html, /What “transcribe video to text” actually does/);
  assert.match(post.html, /Supported video and audio formats, per platform/);
  assert.match(post.html, /Local on-device models vs cloud models/);
  assert.match(post.html, /ElevenLabs Scribe v2/);
  assert.match(post.html, /Whisper Large v3/);
  assert.match(post.html, /Parakeet/);
  assert.match(post.html, /audio extracted on the PC\. Not WebM/);
  assert.doesNotMatch(post.html, /Not yet\. Extract the audio track first/);
  assert.match(post.html, /does <strong>not<\/strong> attach speaker labels/);
  assert.match(post.html, /Honest comparison with cloud SaaS/);
  assert.match(post.html, /does not write SRT, VTT, PDF, or DOCX/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/docs\/models"/);
  assert.match(post.html, /href="\/docs\/vocabulary"/);
  assert.match(post.html, /href="\/en\/blog\/video-audio-transcription"/);
  assert.match(post.html, /href="\/en\/blog\/best-dictation-software"/);
  assert.match(post.html, /href="\/en\/linux"/);
  assert.doesNotMatch(post.html, /From Outrank/);
  assert.doesNotMatch(post.html, /4\.5 billion|15\.6%/);
  const entries = await sitemap();
  assert.equal(
    entries.filter((entry) => entry.url === VIDEO_TRANSCRIPTION_URL).length,
    1,
  );
});

test("the video audio transcription post is a workflow guide distinct from the software page", async () => {
  rows = [stored(VIDEO_AUDIO_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(VIDEO_AUDIO_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Video Audio Transcription: Meetings to Text (${YEAR})`,
  );
  assert.match(post.frontMatter.title, /Video Audio Transcription/i);
  assert.match(post.frontMatter.description, /Transcribe audio from video/i);
  assert.match(post.frontMatter.description, /Audio and video transcription/i);
  assertSeoPost(post);
  assert.match(post.html, /video audio transcription/i);
  assert.match(post.html, /transcribe audio from video/i);
  assert.match(post.html, /audio and video transcription/i);
  assert.match(post.html, /The job: speech out of a recording, into clean text/);
  assert.match(post.html, /Custom vocabulary for names, products, and jargon/);
  assert.match(post.html, /Post-processing modes for a readable draft/);
  assert.match(post.html, /Meeting<\/strong> preset/);
  assert.match(post.html, /does <strong>not<\/strong> attach speaker labels/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/docs\/models"/);
  assert.match(post.html, /href="\/docs\/vocabulary"/);
  assert.match(post.html, /href="\/docs\/transcription-modes"/);
  assert.match(post.html, /href="\/en\/blog\/video-transcription-software"/);
  assert.match(post.html, /href="\/en\/linux"/);
  assert.doesNotMatch(post.html, /From Outrank/);
  assert.doesNotMatch(post.html, /\$0\.10|\$1\.50/);
  const entries = await sitemap();
  assert.equal(
    entries.filter((entry) => entry.url === VIDEO_AUDIO_URL).length,
    1,
  );
});

test("the legal transcription post is a buyer comparison without HIPAA claims", async () => {
  rows = [stored(LEGAL_SLUG, "2026-01-01", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(LEGAL_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Legal Transcription Software for Lawyers (${YEAR})`,
  );
  assert.match(post.frontMatter.title, /Legal Transcription Software/i);
  assert.match(post.frontMatter.description, /legal transcription software/i);
  assert.match(post.frontMatter.description, /Dragon Legal/);
  assertSeoPost(post);
  assert.match(post.html, /Client confidentiality and local \/ offline transcription/);
  assert.match(post.html, /Legal terminology and custom vocabulary/);
  assert.match(post.html, /Desktop dictation vs audio file transcription/);
  assert.match(post.html, /HyperWhisper vs Dragon Legal vs Rev vs Otter vs Trint/);
  assert.match(post.html, /not offered as HIPAA-compliant/i);
  assert.match(post.html, /does not sign a BAA/);
  assert.match(post.html, /400 million words/);
  assert.match(post.html, /href="https:\/\/dragon\.nuance\.com\/en-us\/dragon-legal"/);
  assert.match(post.html, /href="https:\/\/www\.rev\.com\/"/);
  assert.match(post.html, /href="https:\/\/otter\.ai\/"/);
  assert.match(post.html, /href="https:\/\/trint\.com\/"/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/en\/blog\/hipaa-compliant-transcription"/);
  assert.match(post.html, /href="\/en\/blog\/how-to-transcribe-audio-to-text"/);
  assert.doesNotMatch(post.html, /HIPAA-compliant dictation/i);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === LEGAL_URL).length, 1);
});

test("the speaker identification post is distinct from diarization and does not claim HyperWhisper IDs speakers", async () => {
  rows = [
    stored(IDENTIFICATION_SLUG, "2026-09-01", "<p>From Outrank 80.5% 3.09% EER</p>"),
  ];
  const post = await blog.getBlogPost(IDENTIFICATION_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    "Speaker Identification vs Diarization: Who Is This",
  );
  assert.match(post.frontMatter.title, /Speaker Identification vs Diarization/);
  assert.match(post.frontMatter.description, /speaker identification/i);
  assert.match(post.frontMatter.description, /diarization/i);
  assertSeoPost(post);
  assert.match(post.html, /speaker identification/i);
  assert.match(post.html, /biometric speaker verification/i);
  assert.match(post.html, /automatic speaker identification/i);
  assert.match(post.html, /who is this person/i);
  assert.match(post.html, /who spoke when/i);
  assert.match(post.html, /How to identify speakers in a recording/);
  assert.match(post.html, /How accurate is speaker detection in conference recordings/);
  assert.match(post.html, /href="https:\/\/en\.wikipedia\.org\/wiki\/Speaker_recognition"/);
  assert.match(
    post.html,
    /href="https:\/\/docs\.nvidia\.com\/nemo-framework\/user-guide\/latest\/nemotoolkit\/asr\/speaker_recognition\/intro\.html"/,
  );
  assert.match(post.html, /href="https:\/\/sre\.nist\.gov\/"/);
  assert.match(post.html, /href="\/en\/blog\/speaker-diarization"/);
  assert.match(post.html, /Does HyperWhisper do speaker identification/);
  assert.match(post.html, /does <strong>not<\/strong> identify speakers/i);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/docs\/file-transcription"/);
  assert.doesNotMatch(post.html, /80\.5%|3\.09%/);
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === IDENTIFICATION_URL).length, 1);
});

test("the offline speech-to-text post compares platforms and stays honest about phones", async () => {
  rows = [stored(OFFLINE_SLUG, "2026-06-05", "<p>From Outrank</p>")];
  const post = await blog.getBlogPost(OFFLINE_SLUG);
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    "Offline Speech to Text: On-Device, Private",
  );
  assert.match(post.frontMatter.title, /offline speech to text/i);
  assert.match(post.frontMatter.description, /on-device/i);
  assert.match(post.frontMatter.description, /Mac, Windows, and Linux/i);
  assertSeoPost(post);
  assert.match(post.html, /offline speech to text/i);
  assert.match(post.html, /on-device/i);
  assert.match(post.html, /local transcription/i);
  assert.match(post.html, /Android speech to text offline/i);
  assert.match(post.html, /C# speech to text offline/i);
  assert.match(post.html, /AI meeting transcription software that works offline/i);
  assert.match(post.html, /not an Android app/i);
  assert.match(post.html, /not on the App Store/i);
  assert.match(post.html, /not a NuGet speech SDK/i);
  assert.match(post.html, /does not join Zoom/i);
  assert.match(post.html, /href="\/docs\/models"/);
  assert.match(post.html, /href="\/en\/linux"/);
  assert.match(post.html, /href="\/en\/download"/);
  assert.match(post.html, /href="\/en\/blog\/free-speech-to-text-software"/);
  assert.match(
    post.html,
    /href="\/en\/blog\/mac-voice-dictation-software">best dictation software for Mac</,
  );
  assert.doesNotMatch(post.html, /From Outrank/);
  const entries = await sitemap();
  assert.equal(entries.filter((entry) => entry.url === OFFLINE_URL).length, 1);
  const offline = entries.find((entry) => entry.url === OFFLINE_URL);
  assert.ok(offline?.lastModified);
  assert.equal(
    new Date(offline.lastModified).toISOString(),
    "2026-12-17T16:00:00.000Z",
  );
});

test("sitemap lastmod uses the post updated timestamp, never today", async () => {
  const published = "2026-01-15T00:00:00.000Z";
  const updated = "2026-03-20T12:00:00.000Z";
  const slug = "stored-lastmod-post";
  const row = stored(slug, published);
  row.updatedAt = new Date(updated);
  rows = [row];
  const entries = await sitemap();
  const entry = entries.find(
    (item) => item.url === `https://www.hyperwhisper.com/en/blog/${slug}`,
  );
  assert.ok(entry);
  assert.ok(entry.lastModified);
  assert.equal(new Date(entry.lastModified).toISOString(), updated);
  const today = new Date().toISOString().slice(0, 10);
  assert.notEqual(new Date(entry.lastModified).toISOString().slice(0, 10), today);

  const diarization = entries.find((item) => item.url === DIARIZATION_URL);
  assert.ok(diarization?.lastModified);
  assert.equal(
    new Date(diarization.lastModified).toISOString(),
    "2026-12-13T18:00:00.000Z",
  );

  const home = entries.find((item) => item.url === "https://www.hyperwhisper.com/en");
  assert.ok(home);
  assert.equal(home.lastModified, undefined);

  const aqua = entries.find((item) => item.url === AQUA_URL);
  assert.ok(aqua?.lastModified);
  assert.equal(
    new Date(aqua.lastModified).toISOString(),
    "2026-12-31T12:00:00.000Z",
  );
});

test("a stored Outrank title with a 20xx stamp uses the current year at render", async () => {
  const row = stored("stale-year-guide", "2026-06-01", "<p>Updated February 14, 2026. From Outrank.</p>");
  row.title = "Which Voice-to-Text App Is Better in 2026?";
  row.description = "A detailed comparison for 2026.";
  rows = [row];
  const listed = (await blog.getBlogPosts()).find(
    (post) => post.slug === "stale-year-guide",
  );
  assert.equal(
    listed?.frontMatter.title,
    `Which Voice-to-Text App Is Better in ${YEAR}?`,
  );
  assert.equal(listed?.frontMatter.description, `A detailed comparison for ${YEAR}.`);
  const post = await blog.getBlogPost("stale-year-guide");
  assert.ok(post);
  assert.equal(
    post.frontMatter.title,
    `Which Voice-to-Text App Is Better in ${YEAR}?`,
  );
  assert.match(post.html, /Updated February 14, 2026/);
  assert.doesNotMatch(post.html, /\{\{YEAR\}\}/);
});

test("code posts never leak the year token after render", async () => {
  rows = [];
  const post = await blog.getBlogPost(IPHONE_SLUG);
  assert.ok(post);
  assert.doesNotMatch(post.frontMatter.title, /\{\{YEAR\}\}/);
  assert.doesNotMatch(post.frontMatter.description, /\{\{YEAR\}\}/);
  assert.doesNotMatch(post.html, /\{\{YEAR\}\}/);
  assert.match(post.frontMatter.title, new RegExp(`\\(${YEAR}\\)`));
});

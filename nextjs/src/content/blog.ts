
import { and, desc, eq } from "drizzle-orm";

import { db } from "@/src/db";
import { blogPosts, type BlogPostRow } from "@/src/db/schema/blog-posts";
import {
  lazyLoadBodyImages,
  scrollableBodyTables,
} from "@/src/content/blog-html";
import { sanitizeBlogHtml } from "@/src/content/sanitize-blog-html";
import { aiAppsForIphone } from "@/src/content/code-posts/ai-apps-for-iphone";
import { audioFileTranscription } from "@/src/content/code-posts/audio-file-transcription";
import { bestAiWritingAssistant } from "@/src/content/code-posts/best-ai-writing-assistant";
import { cloudProductivityApps } from "@/src/content/code-posts/cloud-productivity-apps";
import { speechToTextRealTimeStreamingComparison } from "@/src/content/code-posts/speech-to-text-real-time-streaming-comparison";
import { hyperwhisperVsAquaVoice } from "@/src/content/code-posts/hyperwhisper-vs-aqua-voice";
import { hyperwhisperVsMacwhisper } from "@/src/content/code-posts/hyperwhisper-vs-macwhisper";
import { hyperwhisperVsSpeechify } from "@/src/content/code-posts/hyperwhisper-vs-speechify";
import { hyperwhisperVsTypeless } from "@/src/content/code-posts/hyperwhisper-vs-typeless";
import { hyperwhisperVsVoibe } from "@/src/content/code-posts/hyperwhisper-vs-voibe";
import { hyperwhisperVsWillowVoice } from "@/src/content/code-posts/hyperwhisper-vs-willow-voice";
import { bestDictationPrograms } from "@/src/content/code-posts/best-dictation-programs";
import { bestDictationSoftware } from "@/src/content/code-posts/best-dictation-software";
import { bestDictationSoftwareForWindows } from "@/src/content/code-posts/best-dictation-software-for-windows";
import { bestDictationSoftwareForWriters } from "@/src/content/code-posts/best-dictation-software-for-writers";
import { bestVoiceRecognitionSoftware } from "@/src/content/code-posts/best-voice-recognition-software";
import { bestVoiceToTextApp } from "@/src/content/code-posts/best-voice-to-text-app";
import { freeSpeechToTextApp } from "@/src/content/code-posts/free-speech-to-text-app";
import { freeSpeechToTextSoftware } from "@/src/content/code-posts/free-speech-to-text-software";
import { hipaaCompliantTranscription } from "@/src/content/code-posts/hipaa-compliant-transcription";
import { howToTranscribeAudioToText } from "@/src/content/code-posts/how-to-transcribe-audio-to-text";
import { speakerDiarization } from "@/src/content/code-posts/speaker-diarization";
import { speakerIdentification } from "@/src/content/code-posts/speaker-identification";
import { speechToTextAccuracy } from "@/src/content/code-posts/speech-to-text-accuracy";
import { speechToTextInSpanish } from "@/src/content/code-posts/speech-to-text-in-spanish";
import { voicemailToText } from "@/src/content/code-posts/voicemail-to-text";
import { whisperTextToSpeech } from "@/src/content/code-posts/whisper-text-to-speech";
import { hyperwhisperVsHandyVsFluidvoice } from "@/src/content/code-posts/hyperwhisper-vs-handy-vs-fluidvoice";
import { hyperwhisperVsSpokenly } from "@/src/content/code-posts/hyperwhisper-vs-spokenly";
import { hyperwhisperVsSuperwhisper } from "@/src/content/code-posts/hyperwhisper-vs-superwhisper";
import { hyperwhisperVsVoiceink } from "@/src/content/code-posts/hyperwhisper-vs-voiceink";
import { hyperwhisperVsWisprFlow } from "@/src/content/code-posts/hyperwhisper-vs-wispr-flow";
import { macVoiceDictationSoftware } from "@/src/content/code-posts/mac-voice-dictation-software";
import { medicalDictationSoftwareMac } from "@/src/content/code-posts/medical-dictation-software-mac";
import { medicalDragonDictationSoftware } from "@/src/content/code-posts/medical-dragon-dictation-software";
import { offlineSpeechToText } from "@/src/content/code-posts/offline-speech-to-text";
import { dictationNotWorkingOnMac } from "@/src/content/code-posts/dictation-not-working-on-mac";
import { howToUseDictationOnAMac } from "@/src/content/code-posts/how-to-use-dictation-on-a-mac";
import { legalTranscriptionSoftware } from "@/src/content/code-posts/legal-transcription-software";
import { medicalVoiceRecognition } from "@/src/content/code-posts/medical-voice-recognition";
import { dictateInGmail } from "@/src/content/code-posts/dictate-in-gmail";
import { medicalDictationExamples } from "@/src/content/code-posts/medical-dictation-examples";
import { mostAccurateDictationSoftware } from "@/src/content/code-posts/most-accurate-dictation-software";
import { depositionTranscription } from "@/src/content/code-posts/deposition-transcription";
import { codingByVoice } from "@/src/content/code-posts/coding-by-voice";
import { videoTranscriptionSoftware } from "@/src/content/code-posts/video-transcription-software";
import { videoAudioTranscription } from "@/src/content/code-posts/video-audio-transcription";
import { applySeoYear } from "@/src/content/seo-year";

const BLOG_LOCALE = "en";

export type BlogPostFrontMatter = {
  title: string;
  description: string;
  date: string;
  /**
   * When the body last changed. Sitemap lastmod and JSON-LD dateModified use
   * this; `date` stays the published timestamp for listing order.
   */
  updated?: string;
  image?: string;
  imageAlt?: string;
  tags?: string[];
  slug?: string;
};

export type BlogPostSummary = {
  locale: string;
  slug: string;
  frontMatter: BlogPostFrontMatter;
};

export type BlogPost = BlogPostSummary & {
  /**
   * The source text of a code post. Never read from the database: the stored
   * markdown is not rendered anywhere, and selecting it moved about 2 MB per
   * query (#2989).
   */
  content?: string;
  html: string;
};

function normalizeSlug(value: string) {
  return value.replace(/^\/+|\/+$/g, "");
}

/**
 * The columns used by the blog index and sitemap. Neither body
 * column is in it: together they are most of the table's bytes (#2989).
 */
const SUMMARY_COLUMNS = {
  locale: blogPosts.locale,
  slug: blogPosts.slug,
  title: blogPosts.title,
  description: blogPosts.description,
  imageUrl: blogPosts.imageUrl,
  imageAlt: blogPosts.imageAlt,
  tags: blogPosts.tags,
  publishedAt: blogPosts.publishedAt,
  updatedAt: blogPosts.updatedAt,
};

/** One post's page: the summary columns and the stored HTML, never the markdown. */
const POST_COLUMNS = { ...SUMMARY_COLUMNS, contentHtml: blogPosts.contentHtml };

type SummaryRow = Pick<BlogPostRow, keyof typeof SUMMARY_COLUMNS>;
type PostRow = Pick<BlogPostRow, keyof typeof POST_COLUMNS>;

function rowToSummary(row: SummaryRow): BlogPostSummary {
  const frontMatter: BlogPostFrontMatter = {
    title: row.title,
    description: row.description ?? "",
    date: row.publishedAt.toISOString(),
    updated: row.updatedAt.toISOString(),
    image: row.imageUrl ?? undefined,
    imageAlt: row.imageAlt ?? undefined,
    tags: row.tags ?? [],
    slug: row.slug,
  };

  return {
    locale: row.locale,
    slug: normalizeSlug(row.slug),
    frontMatter,
  };
}

function rowToPost(row: PostRow): BlogPost {
  return { ...rowToSummary(row), html: row.contentHtml };
}

// Database failures must propagate. Returning an empty list would replace a
// good cached page and remove every stored post from the sitemap.
/** Every stored English post, newest first, without either body column. */
async function readPostSummaries(): Promise<BlogPostSummary[]> {
  const rows = await db
    .select(SUMMARY_COLUMNS)
    .from(blogPosts)
    .where(eq(blogPosts.locale, BLOG_LOCALE))
    .orderBy(desc(blogPosts.publishedAt));

  return withCodePosts(rows.map(rowToSummary));
}

/**
 * Posts written in the repo rather than published by Outrank, such as a
 * comparison page that has to cite its sources. They render, list and enter
 * the sitemap exactly like a stored post. A code post with the same slug
 * replaces a stored row, so fact-checked copy in git is what the site serves.
 */
const CODE_POSTS: BlogPost[] = [
  hyperwhisperVsAquaVoice,
  hyperwhisperVsMacwhisper,
  hyperwhisperVsSpeechify,
  hyperwhisperVsTypeless,
  hyperwhisperVsVoibe,
  hyperwhisperVsWillowVoice,
  bestAiWritingAssistant,
  cloudProductivityApps,
  speechToTextRealTimeStreamingComparison,
  audioFileTranscription,
  aiAppsForIphone,
  bestDictationPrograms,
  bestDictationSoftware,
  bestDictationSoftwareForWindows,
  bestDictationSoftwareForWriters,
  bestVoiceRecognitionSoftware,
  bestVoiceToTextApp,
  freeSpeechToTextApp,
  freeSpeechToTextSoftware,
  hipaaCompliantTranscription,
  howToTranscribeAudioToText,
  speakerDiarization,
  speakerIdentification,
  speechToTextAccuracy,
  speechToTextInSpanish,
  voicemailToText,
  whisperTextToSpeech,
  hyperwhisperVsSpokenly,
  hyperwhisperVsHandyVsFluidvoice,
  hyperwhisperVsSuperwhisper,
  hyperwhisperVsVoiceink,
  hyperwhisperVsWisprFlow,
  macVoiceDictationSoftware,
  medicalDictationSoftwareMac,
  medicalDragonDictationSoftware,
  offlineSpeechToText,
  dictationNotWorkingOnMac,
  howToUseDictationOnAMac,
  legalTranscriptionSoftware,
  medicalVoiceRecognition,
  dictateInGmail,
  medicalDictationExamples,
  mostAccurateDictationSoftware,
  depositionTranscription,
  codingByVoice,
  videoTranscriptionSoftware,
  videoAudioTranscription,
];

/**
 * Outrank slugs that the Worker redirects onto a code post. Drop them from the
 * index and the sitemap so crawlers never see a URL that only redirects.
 * getBlogPost also refuses them, so a missed redirect cannot serve the old
 * body as a duplicate of the canonical page.
 */
export const REDIRECTED_BLOG_SLUGS = new Set([
  "good-dictation-software",
  "dictation-mac-not-working",
  "medical-voice-recognition-software",
]);

function withCodePosts(stored: BlogPostSummary[]): BlogPostSummary[] {
  const codeSlugs = new Set(CODE_POSTS.map((post) => post.slug));

  return [
    ...stored.filter(
      (post) =>
        !codeSlugs.has(post.slug) && !REDIRECTED_BLOG_SLUGS.has(post.slug),
    ),
    ...CODE_POSTS.map(({ locale, slug, frontMatter }) => ({
      locale,
      slug,
      frontMatter,
    })),
  ]
    .sort(
      (a, b) => Date.parse(b.frontMatter.date) - Date.parse(a.frontMatter.date),
    )
    .map((post) => applySeoYear(post));
}

export async function getBlogPosts(): Promise<BlogPostSummary[]> {
  return readPostSummaries();
}

/**
 * One stored English post, found through the blog_posts_locale_slug_unique
 * index. Every stored slug comes from the webhook's slugify(), which leaves no
 * "/" in it, so matching the normalised slug exactly finds the same row the old
 * whole-table .find() over normalizeSlug(row.slug) did.
 */
async function readStoredPost(slug: string): Promise<BlogPost | undefined> {
  const [row] = await db
    .select(POST_COLUMNS)
    .from(blogPosts)
    .where(and(eq(blogPosts.locale, BLOG_LOCALE), eq(blogPosts.slug, slug)))
    .limit(1);

  return row ? rowToPost(row) : undefined;
}

export async function getBlogPost(slug: string): Promise<BlogPost | null> {
  const normalizedSlug = normalizeSlug(slug);
  if (REDIRECTED_BLOG_SLUGS.has(normalizedSlug)) return null;
  // A code post replaces a stored row with the same slug, so a code slug never
  // reaches the database.
  const stored =
    CODE_POSTS.find((item) => item.slug === normalizedSlug) ??
    (await readStoredPost(normalizedSlug));

  if (!stored) return null;
  // Fill {{YEAR}} (and leftover 20xx title stamps) at request time so SERP
  // titles do not go stale on 1 January. HTML only substitutes the token, so
  // "Updated 9 December 2026" stays a dated fact.
  const dated = applySeoYear(stored);
  // Sanitise again on read, so a row stored before the webhook sanitised its
  // HTML is covered too (#2009). It runs first, so the lazy-load attributes
  // added below are never stripped.
  const post = { ...dated, html: sanitizeBlogHtml(dated.html) };

  // Only the post being shown needs its stored body rewritten (#919, #2112).
  return { ...post, html: scrollableBodyTables(lazyLoadBodyImages(post.html)) };
}

export async function getAllBlogPosts(): Promise<BlogPostSummary[]> {
  return getBlogPosts();
}

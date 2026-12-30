import type { BlogPost } from "@/src/content/blog";

import { desktopPlatforms, desktopPricing } from "./hyperwhisper-desktop";

const html = `
<p>Decide which direction you need first. Do you want to hear a document, dictate a new one, or do both? A comparison between Speechify and HyperWhisper depends on that answer.</p>

<h2>Reading aloud and writing by voice</h2>

<table>
  <thead><tr><th>Your goal</th><th>What to try</th><th>What to check</th></tr></thead>
  <tbody>
    <tr><td>Listen to an article</td><td>Open a typical article in the Speechify reader.</td><td>Listen through a heading, a footnote and a page break. Can you follow the reading order?</td></tr>
    <tr><td>Draft a response</td><td>Dictate into your editor with HyperWhisper.</td><td>Check where the text lands and whether quoted names are correct.</td></tr>
    <tr><td>Review what you said</td><td>Play the original recording in HyperWhisper <a href="/docs/history">History</a>.</td><td>Compare the recording with the transcript before editing.</td></tr>
  </tbody>
</table>

<p>HyperWhisper plays your recorded voice. It does not read a newly edited document aloud. If listening back to the final draft matters, open that text in a reader after dictation.</p>

<h2>Try a draft without Cloud credits</h2>

<p>Download a local model. Select <strong>On Device</strong> in your <a href="/docs/transcription-modes">mode</a> and turn AI post-processing off. Dictate a paragraph, edit it and read it back in your preferred reader.</p>
${desktopPlatforms}
${desktopPricing}
`;

export const hyperwhisperVsSpeechify: BlogPost = {
  locale: "en",
  slug: "hyperwhisper-vs-speechify",
  frontMatter: {
    title: "HyperWhisper vs Speechify for Writing and Listening",
    description:
      "Choose the right tool for dictating a draft, listening to a document or checking a transcript against your original recording.",
    date: "2026-12-30T00:00:00.000Z",
    tags: ["Comparison", "Speechify", "Dictation"],
    slug: "hyperwhisper-vs-speechify",
  },
  content: "",
  html,
};

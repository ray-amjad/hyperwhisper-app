import type { BlogPost } from "@/src/content/blog";

import { desktopPricing } from "./hyperwhisper-desktop";

const html = `
<p>Pick a writing assistant by the edit you make most often. If you have the words but struggle to get them onto the page, try dictation. If you have a complete draft, start with the editing tools in your document editor.</p>

<h2>Choose a starting point for your draft</h2>

<table>
  <thead><tr><th>What you have</th><th>What you need</th><th>First tool to try</th></tr></thead>
  <tbody>
    <tr><td>A sentence in your head</td><td>Your own words on the page</td><td>A local dictation model with cleanup off</td></tr>
    <tr><td>A rambling voice memo</td><td>Headings and bullet points</td><td>The Note preset in HyperWhisper</td></tr>
    <tr><td>A spoken reply</td><td>A greeting, message and sign-off</td><td>The Mail preset</td></tr>
    <tr><td>A finished document</td><td>Small fixes you can accept individually</td><td>A spelling and grammar checker</td></tr>
  </tbody>
</table>

<h2>How much editing should you hand over?</h2>

<p>Try dictating “We could ship Friday if the tests pass.” A rewrite that says “We’ll ship Friday” has dropped a condition. Underline the words that carry uncertainty in your draft and check them after each rewrite.</p>

<p>In <a href="/docs/transcription-modes">HyperWhisper modes</a>, turn AI post-processing off to get a baseline transcript. Try a second version with your chosen preset. Keep the faster workflow only if it preserves those conditions.</p>

<h2>What does writing by voice cost?</h2>
${desktopPricing}
<p>For a draft that uses no credits, choose an on-device transcription model and leave Cloud cleanup off. If you enable Cloud post-processing, budget for that step separately.</p>
`;

export const bestAiWritingAssistant: BlogPost = {
  locale: "en",
  slug: "best-ai-writing-assistant",
  frontMatter: {
    title: "How to Choose the Best AI Writing Assistant for Your Draft",
    description:
      "Match dictation, AI cleanup or a grammar checker to the edit you need. Try a simple test for changes to your meaning.",
    date: "2026-12-30T00:00:00.000Z",
    tags: ["Writing", "AI", "Dictation"],
    slug: "best-ai-writing-assistant",
  },
  content: "",
  html,
};

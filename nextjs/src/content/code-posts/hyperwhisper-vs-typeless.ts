import type { BlogPost } from "@/src/content/blog";

import { desktopPlatforms, desktopPricing } from "./hyperwhisper-desktop";

const html = `
<p>Give Typeless and HyperWhisper the same messy voice note. Include a correction, a deadline and a question. The useful draft is the one you can send without accidentally making a promise.</p>

<h2>Test how each app edits your words</h2>

<p>Try saying “I can send the outline on Thursday, sorry, Friday. Could you check the figures first? I might have the charts ready too.”</p>

<table>
  <thead><tr><th>Look for</th><th>What a useful draft keeps</th><th>Why it matters</th></tr></thead>
  <tbody>
    <tr><td>The correction</td><td>Friday as the deadline</td><td>Two dates leave the recipient guessing.</td></tr>
    <tr><td>The request</td><td>A question about checking the figures</td><td>A request can turn into an instruction during cleanup.</td></tr>
    <tr><td>The qualifier</td><td>“Might” before the charts</td><td>The charts are still tentative.</td></tr>
  </tbody>
</table>

<h2>Compare raw text with the edited draft</h2>

<p>In HyperWhisper, run the example with AI post-processing off. Then try the <a href="/docs/transcription-modes">Message and Mail presets</a>. Compare the drafts with the original words to see which changes came from recognition and which came from editing.</p>

<p>Repeat the test in Typeless with your usual settings. Count corrections to meaning separately from changes to punctuation. A missing “might” is easy to overlook in a tidy paragraph.</p>
${desktopPlatforms}
${desktopPricing}
`;

export const hyperwhisperVsTypeless: BlogPost = {
  locale: "en",
  slug: "hyperwhisper-vs-typeless",
  frontMatter: {
    title: "HyperWhisper vs Typeless for Cleaning Up Voice Notes",
    description:
      "Test how each dictation app handles a spoken correction, a deadline and a tentative promise in the same message.",
    date: "2026-12-30T00:00:00.000Z",
    tags: ["Comparison", "Typeless", "Dictation"],
    slug: "hyperwhisper-vs-typeless",
  },
  content: "",
  html,
};

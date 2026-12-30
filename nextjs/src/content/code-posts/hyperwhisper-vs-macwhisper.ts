import type { BlogPost } from "@/src/content/blog";

import { desktopPlatforms, desktopPricing } from "./hyperwhisper-desktop";

const html = `
<p>Start with the task you repeat most. Turning an hour of recorded audio into notes calls for a different test than dictating a two-line reply. Try both in MacWhisper and HyperWhisper on the same Mac.</p>

<h2>Compare a recording and a live draft</h2>

<table>
  <thead><tr><th>What to compare</th><th>HyperWhisper</th><th>MacWhisper</th></tr></thead>
  <tbody>
    <tr><td>Desktop support</td><td>macOS, Windows, and Linux</td><td>Mac only</td></tr>
    <tr><td>Transcribe an interview</td><td>Open <strong>Transcribe File</strong> in the menu bar and pick a mode with AI post-processing off.</td><td>Use the same recording. Check speaker changes, names and quotes against the audio.</td></tr>
    <tr><td>Find a quote later</td><td>Search <a href="/docs/history">History</a> for a phrase and play back the recording.</td><td>Time how long it takes to find and verify that phrase again.</td></tr>
    <tr><td>Dictate a reply</td><td>Place the cursor in a draft and use the Mail preset.</td><td>Count the steps from speaking to an editable draft.</td></tr>
  </tbody>
</table>

<p>If you need speaker labels, check that requirement first. HyperWhisper produces a transcript without identifying individual speakers. The Meeting preset extracts decisions and action items.</p>

<h2>Do you also work away from your Mac?</h2>

<p>If you move between computers, check <a href="/docs/file-transcription">supported file formats</a> on each one. For example, a Mac can import a MOV directly. On Windows, extract the audio first.</p>
${desktopPlatforms}
${desktopPricing}
`;

export const hyperwhisperVsMacwhisper: BlogPost = {
  locale: "en",
  slug: "hyperwhisper-vs-macwhisper",
  frontMatter: {
    title: "HyperWhisper vs MacWhisper for Files and Everyday Dictation",
    description:
      "Try a recorded interview, a quote search and an email draft to see which Mac transcription workflow fits your day.",
    date: "2026-12-30T00:00:00.000Z",
    tags: ["Comparison", "MacWhisper", "macOS"],
    slug: "hyperwhisper-vs-macwhisper",
  },
  content: "",
  html,
};

import type { BlogPost } from "@/src/content/blog";

import { desktopPlatforms, desktopPricing } from "./hyperwhisper-desktop";

const html = `
<p>Try the same bug report in Aqua Voice and HyperWhisper. A polished paragraph can hide a broken command. Check the command first, then count how many edits you need before you can file the report.</p>

<h2>Dictate a bug report in two parts</h2>

<p>Start in the issue description. Say “The upload stops at ninety percent when I switch networks.” Then move to a code block and dictate a short function call you know by heart.</p>

<table>
  <thead><tr><th>Test in both apps</th><th>HyperWhisper setup</th><th>Check the result</th></tr></thead>
  <tbody>
    <tr><td>Explain the failure</td><td>Use the Hyper preset.</td><td>Did the percentage and the order of events survive?</td></tr>
    <tr><td>Dictate a function call</td><td>Use Code and say “open paren” and “close paren.”</td><td>Are the brackets balanced? Did a period appear after the call?</td></tr>
    <tr><td>Repeat the project name</td><td>Add its spelling to <a href="/docs/vocabulary">Vocabulary</a>.</td><td>Does the spelling hold across several sentences?</td></tr>
  </tbody>
</table>

<p>Choose the app that leaves fewer mistakes in the part you edit most. If you mostly write tickets, try a full ticket before judging the tools on a single line of code.</p>

<h2>Using HyperWhisper for code</h2>

<p>Save separate <a href="/docs/transcription-modes">modes</a> for prose and code. To measure speech recognition alone, turn off AI post-processing and compare the raw transcripts first.</p>
${desktopPlatforms}
${desktopPricing}
`;

export const hyperwhisperVsAquaVoice: BlogPost = {
  locale: "en",
  slug: "hyperwhisper-vs-aqua-voice",
  frontMatter: {
    title: "HyperWhisper vs Aqua Voice for Dictating Code and Bug Reports",
    description:
      "Compare dictated prose and code in the same issue. Check symbols, project names and numbers before choosing a dictation app.",
    date: "2026-12-30T00:00:00.000Z",
    tags: ["Comparison", "Aqua Voice", "Coding"],
    slug: "hyperwhisper-vs-aqua-voice",
  },
  content: "",
  html,
};

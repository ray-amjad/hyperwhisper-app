import type { BlogPost } from "@/src/content/blog";

import { desktopPlatforms, desktopPricing } from "./hyperwhisper-desktop";

const html = `
<p>Check your Mac’s processor before comparing Voibe and HyperWhisper. Open <strong>Apple menu → About This Mac</strong>. A Chip entry identifies Apple Silicon. A Processor entry names the Intel chip.</p>

<h2>Which computer will you dictate on?</h2>

<table>
  <thead><tr><th>Computer</th><th>What to try</th></tr></thead>
  <tbody>
    <tr><td>Apple Silicon Mac</td><td>Try Voibe and HyperWhisper with the same microphone, language and paragraph.</td></tr>
    <tr><td>Intel Mac</td><td>Voibe requires Apple Silicon. HyperWhisper supports Intel Macs running macOS 14.6 or later.</td></tr>
    <tr><td>A second desktop</td><td>Check that your preferred <a href="/docs/models">local model</a> is available on each computer before settling on it.</td></tr>
  </tbody>
</table>

<h2>Test offline dictation on the hardware you own</h2>

<p>In HyperWhisper, download a local model from Model Library. Select On Device in your mode and turn AI post-processing off. Disconnect from the network and dictate a short paragraph into a blank document.</p>

<p>Time the gap between releasing the shortcut and seeing the text. Repeat with a longer paragraph. If a smaller model saves two seconds but misses three names, include the time you spend correcting them.</p>

<p>On an Apple Silicon Mac, repeat the offline test in Voibe. Keep the rest of your usual apps open so the test reflects an ordinary workday.</p>
${desktopPlatforms}
${desktopPricing}
`;

export const hyperwhisperVsVoibe: BlogPost = {
  locale: "en",
  slug: "hyperwhisper-vs-voibe",
  frontMatter: {
    title: "HyperWhisper vs Voibe for Offline Mac Dictation",
    description:
      "Check your Mac’s processor, choose a local model and compare offline dictation speed with editing time included.",
    date: "2026-12-30T00:00:00.000Z",
    tags: ["Comparison", "Voibe", "Offline"],
    slug: "hyperwhisper-vs-voibe",
  },
  content: "",
  html,
};

import type { BlogPost } from "@/src/content/blog";

import { desktopPlatforms, desktopPricing } from "./hyperwhisper-desktop";

const html = `
<p>Try a week’s worth of recurring names in Willow Voice and HyperWhisper. Pick a surname, a project with unusual capitalization and an acronym that sounds like a common word. Write down the intended spellings before you start.</p>

<h2>Test a word in more than one sentence</h2>

<p>Suppose your project is called “North Star” and the project code is “NS”. Dictate the following examples in each app. Keep the same microphone and speak at your normal pace.</p>

<table>
  <thead><tr><th>Say this</th><th>Check for</th></tr></thead>
  <tbody>
    <tr><td>“Please open the North Star brief.”</td><td>Both capitals in the project name</td></tr>
    <tr><td>“Put NS in the subject line.”</td><td>Two letters without extra spaces</td></tr>
    <tr><td>“The north star appears in the photograph.”</td><td>Whether a spelling rule also changes ordinary prose</td></tr>
  </tbody>
</table>

<h2>Adjust one spelling at a time</h2>

<p>Open <a href="/docs/vocabulary">Vocabulary</a> in HyperWhisper. Add a recognition hint when the model struggles to hear a term. If the same wrong phrase keeps appearing, try a text replacement.</p>

<p>Run all three sentences again after each change. A replacement can fix every project mention and still introduce an error elsewhere. Compare the number of manual edits in Willow Voice and HyperWhisper after this second pass.</p>
${desktopPlatforms}
${desktopPricing}
`;

export const hyperwhisperVsWillowVoice: BlogPost = {
  locale: "en",
  slug: "hyperwhisper-vs-willow-voice",
  frontMatter: {
    title: "HyperWhisper vs Willow Voice for Names and Custom Vocabulary",
    description:
      "Test project names, capitalization and acronyms in both dictation apps. Learn when a text replacement can introduce a new error.",
    date: "2026-12-30T00:00:00.000Z",
    tags: ["Comparison", "Willow Voice", "Vocabulary"],
    slug: "hyperwhisper-vs-willow-voice",
  },
  content: "",
  html,
};

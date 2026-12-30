import type { BlogPost } from "@/src/content/blog";

import { desktopPricing } from "./hyperwhisper-desktop";

const html = `
<p>Choose streaming to see words as you speak. Choose a recording mode when you want to finish a thought before the app formats it. In HyperWhisper these options have separate shortcuts and engine settings.</p>

<h2>Compare live speech with a finished recording</h2>

<table>
  <thead><tr><th>What matters</th><th>Streaming</th><th>Recording mode</th></tr></thead>
  <tbody>
    <tr><td>When text appears</td><td>During dictation</td><td>After you stop</td></tr>
    <tr><td>AI cleanup</td><td>No AI post-processing</td><td>Optional, with a preset for each mode</td></tr>
    <tr><td>Local transcription</td><td>Parakeet or Nemotron 3.5 on macOS</td><td>Available on macOS, Windows, and Linux</td></tr>
    <tr><td>Cloud engine</td><td>Choose a live engine under Streaming.</td><td>Choose a provider and model in the mode editor.</td></tr>
  </tbody>
</table>

<h2>Compare the two HyperWhisper Cloud live engines</h2>

<p>Turn on <a href="/docs/streaming-settings">Streaming</a> and select HyperWhisper Cloud. Try Deepgram Nova 3 with an explicit language for vocabulary hints. If you need hints with automatic language detection, try Gemini 3.5 Transcribe.</p>

<p>Read a sentence containing two names and a number. Time the first visible word and the last correction separately. Repeat with a pause halfway through to see where each engine ends the sentence.</p>

<h2>Budget for the engine you use</h2>
${desktopPricing}
<p>Use the <a href="/docs/streaming-settings#hyperwhisper-cloud-live-engine">live engine rates</a> to plan a long session. The balance display estimates minutes using the default recording model, even when you select a different live engine.</p>
`;

export const speechToTextRealTimeStreamingComparison: BlogPost = {
  locale: "en",
  slug: "speech-to-text-real-time-streaming-comparison",
  frontMatter: {
    title: "Real-Time Speech to Text Compared with Recorded Dictation",
    description:
      "Compare live text, AI cleanup and offline options. Test two Cloud streaming engines with the same sentence.",
    date: "2026-12-30T00:00:00.000Z",
    tags: ["Streaming", "Speech-to-Text", "Comparison"],
    slug: "speech-to-text-real-time-streaming-comparison",
  },
  content: "",
  html,
};

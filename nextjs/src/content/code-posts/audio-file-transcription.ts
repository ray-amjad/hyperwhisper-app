import type { BlogPost } from "@/src/content/blog";

const html = `
<p>Import the original recording for audio file transcription. Playing it through a speaker and recording it again adds room noise. HyperWhisper can open audio files directly on macOS, Windows, and Linux.</p>

<h2>Open your recording</h2>

<p>Start with a WAV, MP3 or M4A file. Keep the original until you have checked the transcript. For an exact quote, select a mode with AI post-processing turned off.</p>

<table>
  <thead><tr><th>Desktop</th><th>Where to start</th></tr></thead>
  <tbody>
    <tr><td>macOS</td><td>Open the menu bar icon, choose Transcribe File and select a mode. You can also open a file from Finder with HyperWhisper.</td></tr>
    <tr><td>Windows</td><td>Right-click the tray icon. Open Transcribe File and pick a mode. For video, extract the audio first.</td></tr>
    <tr><td>Linux</td><td>Select your mode, then choose Transcribe File from the Home screen or tray menu.</td></tr>
  </tbody>
</table>

<h2>Check the result in two passes</h2>

<p>First, listen to the opening and closing lines. If either is missing, check that you imported the full recording. Then search the transcript for names, dates and amounts. Play those passages back before quoting them.</p>

<p>For a long recording, check the <a href="/docs/file-transcription">file limits</a> for your chosen provider. A local model avoids Cloud upload limits. If you split a file, check the words at each cut when you join the transcripts.</p>

<p>Need a summary too? Keep a copy of the checked transcript. Use a separate <a href="/docs/transcription-modes">Meeting mode</a> to pull out decisions and next steps.</p>
`;

export const audioFileTranscription: BlogPost = {
  locale: "en",
  slug: "audio-file-transcription",
  frontMatter: {
    title: "Audio File Transcription on macOS, Windows, and Linux",
    description:
      "Open a recording in HyperWhisper, choose a transcription mode and check names, numbers and quotes against the audio.",
    date: "2026-12-30T00:00:00.000Z",
    tags: ["Transcription", "Audio"],
    slug: "audio-file-transcription",
  },
  content: "",
  html,
};

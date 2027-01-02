import type { BlogPost } from "@/src/content/blog";

// Court-reporter official transcripts vs on-device draft/review: buyer
// guidance, not legal advice. File import: docs/file-transcription.mdx and
// how-to-transcribe-audio-to-text.ts (macOS extracts .mp4/.mov/.m4v; Windows
// wav/mp3/m4a/flac/aiff and the same video types; Linux wav/mp3/m4a/flac/ogg/
// webm — video not documented). No speaker diarization
// (speaker-diarization.ts). Local vs Cloud vs BYOK: data-privacy.mdx.
// HyperWhisper is not offered as HIPAA-compliant and does not sign a BAA
// (legal-transcription-software.ts, hipaa-compliant-transcription.ts).
// Vocabulary: docs/vocabulary.mdx; no bundled 400M legal lexicon. Platforms:
// system-requirements.mdx. Rev/Dragon/Otter/Trint facts stay on the legal
// comparison post — do not invent prices, BAAs, or vendor WER.
const html = `
<p><strong>Updated December 25, 2026.</strong> <strong>Deposition transcription</strong> is two jobs that search results mix together. One is the <strong>certified court-reporter transcript</strong> that a filing, a designation, or a record on appeal actually requires. The other is a <strong>fast, private draft</strong> of deposition audio or video you already have — for review, outlines, and privilege-sensitive first reads — using <strong>speech to text for legal deposition</strong> on the workstation so the file never sits in a vendor cloud. <a href="/en/download">HyperWhisper</a> is the second job: local, offline transcription on Mac, Windows, and Linux. It is not a court reporter, not a certified transcript, and not a case workspace.</p>

<p><a href="/en/download">Download HyperWhisper</a> — free desktop app, local models, no account. Keep cloud modes off when privileged audio must stay on the computer.</p>

<h2>Certified court-reporter transcripts vs on-device drafts</h2>

<p>This page is buyer guidance, not legal advice. Attorney-client privilege and work-product protection are duties, not a checkbox on a speech app. A cloud transcriber that keeps the recording is a third party in the path. A local engine that never uploads the file shrinks that surface. Neither fact, by itself, makes the workflow compliant with a bar rule, a protective order, or HIPAA.</p>

<table>
  <thead>
    <tr>
      <th>Deliverable</th>
      <th>What it is for</th>
      <th>What this page covers</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Official / certified transcript</td>
      <td>Court filings, designations, a transcript that has to hold up as a reporter’s work product</td>
      <td>A court reporter (or a vendor that sells that certified product). Not HyperWhisper</td>
    </tr>
    <tr>
      <td>Private draft of a recording you already have</td>
      <td>Review, outlines, quote-hunting, preparing the examiner — a <strong>secure way to transcribe sensitive legal depositions</strong> in-house</td>
      <td>HyperWhisper Transcribe File with a local model. Proofread it. It is not certified and not speaker-labelled</td>
    </tr>
    <tr>
      <td>Live dictation into the brief or email</td>
      <td>Talking into Word, Clio, or Outlook while you work the file</td>
      <td>HyperWhisper global hotkey. Different job from a deposition file</td>
    </tr>
  </tbody>
</table>

<p>If you need the official transcript, hire the reporter (or the service that certifies). If you need a <strong>transcript of video for legal deposition review</strong> tonight, and the recording must not leave the firm’s machines, that is local file transcription. The longer legal-software comparison (Dragon Legal, Rev, Otter, Trint — no invented prices): <a href="/en/blog/legal-transcription-software">legal transcription software</a>.</p>

<h2>Keep privileged audio off third-party clouds</h2>

<p>HyperWhisper has three paths, documented in <a href="/docs/data-privacy">data privacy</a>:</p>

<ul>
  <li><strong>Local models</strong> (Whisper, Parakeet, Nemotron, Qwen3 ASR, and Apple Speech on a Mac) — after you download the model, the recording stays on the computer. No speech vendor receives the audio for that job.</li>
  <li><strong>HyperWhisper Cloud</strong> — audio goes to a backing provider. HyperWhisper does not store the audio on its own servers; provider retention still applies. HyperWhisper does not sign a BAA.</li>
  <li><strong>Your own API key</strong> — the device sends audio to that provider under <em>their</em> terms.</li>
</ul>

<p>For a sensitive deposition you intend to keep in-house, use a local model and leave cloud transcription and cloud post-processing off. Optional AI cleanup sends the <em>transcript</em> to the language-model provider you chose. HyperWhisper is <strong>not offered as HIPAA-compliant</strong> and does not sign a BAA. What “offline” means on each OS: <a href="/en/blog/offline-speech-to-text">offline speech to text</a>.</p>

<h2>Local audio and video file transcription</h2>

<p>Put the recording on disk. Use <a href="/docs/file-transcription">Transcribe File</a>. Local models have no file-size limit. HyperWhisper Cloud’s limit is 128 MB (some engines are smaller). For a file over 128 MB, stay on a local model.</p>

<table>
  <thead>
    <tr>
      <th>Platform</th>
      <th>How</th>
      <th>Audio</th>
      <th>Video (deposition recording)</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>macOS 14.6+</td>
      <td>Menu bar → Transcribe File, or Finder Open With → HyperWhisper</td>
      <td><code>.wav</code>, <code>.mp3</code>, <code>.m4a</code>, <code>.aiff</code>, <code>.ogg</code>, <code>.flac</code></td>
      <td><code>.mp4</code>, <code>.mov</code>, <code>.m4v</code> — audio extracted on the Mac. Not WebM</td>
    </tr>
    <tr>
      <td>Windows 10/11</td>
      <td>Tray → Transcribe File</td>
      <td><code>.wav</code>, <code>.mp3</code>, <code>.m4a</code>, <code>.flac</code>, <code>.aiff</code></td>
      <td><code>.mp4</code>, <code>.mov</code>, <code>.m4v</code> — audio extracted on the PC. Not WebM</td>
    </tr>
    <tr>
      <td>Linux (Ubuntu 22.04+ / Debian 12+, amd64)</td>
      <td>Tray → Transcribe file</td>
      <td><code>.wav</code>, <code>.mp3</code>, <code>.m4a</code>, <code>.flac</code>, <code>.ogg</code>, <code>.webm</code></td>
      <td>Not documented. Extract the audio first</td>
    </tr>
  </tbody>
</table>

<p>Step-by-step: <a href="/en/blog/how-to-transcribe-audio-to-text">how to transcribe audio to text</a>. After a local model is on disk, that path works offline — no network for the transcription step.</p>

<p>HyperWhisper does <strong>not</strong> label speakers. A multi-party deposition lands as one text stream. That is enough for a first read; it is not a reporter’s Q&amp;A layout. See <a href="/en/blog/speaker-diarization">speaker diarization</a> for what that feature is, and that HyperWhisper does not ship it.</p>

<h2>Custom legal vocabulary</h2>

<p>Deposition English is a word list: style of cause, party names, judges, statutes, Latin, local rules. A general engine will mangle them. HyperWhisper does not ship Dragon Legal’s bundled lexicon (Nuance: vocabulary trained on more than 400 million words from legal documents). You add terms in <a href="/docs/vocabulary">custom vocabulary</a> — case names, deponent spellings, exhibit labels — as recognition hints or as replacements. They apply to the raw transcript and to any cleanup pass.</p>

<p>Modes can use a custom prompt (“format as an outline of this examination”) if you turn post-processing on. That pass is optional and, if it is a cloud LLM, the transcript leaves the machine. For privileged files, leave post-processing off, or use local Gemma 4 cleanup on-device.</p>

<h2>Proofreading workflow</h2>

<p>Treat the output as a draft you own:</p>

<ol>
  <li>Import the file with a <strong>local</strong> mode. Confirm Model Library shows an on-device engine, not HyperWhisper Cloud.</li>
  <li>Wait for History. The original audio stays with the entry. Copy, edit in place, or run a different <em>local</em> mode on the same file.</li>
  <li>Fix names, numbers, and “not” / “now” substitutions against the recording. Overall fluency is not the same as a correct proper noun.</li>
  <li>If you need who-spoke-when or a certified page/line transcript, that is a different product. Do not file this draft as if a reporter produced it.</li>
</ol>

<p>Press the global hotkey (default <kbd>⌥</kbd>+<kbd>Space</kbd> on Mac; <kbd>Ctrl</kbd>+<kbd>Alt</kbd> on Windows and Linux) when you are dictating notes <em>about</em> the deposition into the brief. File transcription and live dictation are both local if the mode is local. 8 GB of RAM is recommended.</p>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux. Keep cloud modes off when the recording cannot leave the workstation.</p>

<h2>FAQ</h2>

<h3>What is deposition transcription?</h3>
<p>Turning a deposition recording into text. The official version is a certified court-reporter transcript. A private draft is speech-to-text of the audio or video you already have, for review. Do not treat software output as the official transcript unless your jurisdiction and your vendor say it is.</p>

<h3>Is there speech to text for legal deposition that stays offline?</h3>
<p>Yes, if the file is on the computer and the engine is local. In HyperWhisper: Transcribe File with a downloaded Whisper, Parakeet, or other on-device model. That is not a court reporter and not speaker-labelled.</p>

<h3>What is a secure way to transcribe sensitive legal depositions?</h3>
<p>Keep the recording on machines you control and do not upload it. Local HyperWhisper models do that after the model download. HyperWhisper does not sign a BAA and is not offered as HIPAA-compliant. If a review requires a signed BAA, pick a vendor that will sign one.</p>

<h3>Can I get a transcript of video for legal deposition review?</h3>
<p>On a Mac or a Windows PC, HyperWhisper extracts audio from <code>.mp4</code>, <code>.mov</code>, and <code>.m4v</code> and transcribes it locally. On Linux, extract the audio first, then Transcribe File. Proofread. It is a draft, not a certified transcript.</p>
`;

export const depositionTranscription: BlogPost = {
  locale: "en",
  slug: "deposition-transcription",
  frontMatter: {
    title: "Deposition Transcription: Private Drafts ({{YEAR}})",
    description:
      "Deposition transcription: certified court-reporter transcripts vs private on-device drafts of deposition audio and video. Privileged files stay local.",
    date: "2026-12-25T16:00:00.000Z",
    tags: ["Legal", "Transcription", "Privacy", "Depositions"],
    slug: "deposition-transcription",
  },
  content: "",
  html,
};

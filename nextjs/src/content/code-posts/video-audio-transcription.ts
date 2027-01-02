import type { BlogPost } from "@/src/content/blog";

// Workflow of pulling speech out of recordings (meetings, interviews,
// lectures, podcasts, screen recordings) into clean text — not the
// software-comparison page. Formats and Transcribe File:
// docs/file-transcription.mdx, how-to-transcribe-audio-to-text.ts.
// Modes: transcription-modes.mdx (Hyper, Mail, Note, Meeting, Custom, Off).
// Vocabulary: docs/vocabulary.mdx. Local Gemma 4: docs/models.mdx.
// No speaker diarization (speaker-diarization.ts). History copy/edit:
// docs/history.mdx. Sibling product page: video-transcription-software.ts.
// Do not invent WER, prices, or caption exporters.
const html = `
<p><strong>Updated December 27, 2026.</strong> <strong>Video audio transcription</strong> is the workflow of pulling speech out of a recording you already have — a meeting, an interview, a lecture, a podcast, a screen recording — and turning that soundtrack into clean, usable text. Searchers type <strong>transcribe audio from video</strong> and <strong>audio and video transcription</strong> for the same job: the file exists; the notes do not. This page is that pipeline (import, vocabulary, a cleanup mode, proofread). The catalog of engines, formats, and cloud SaaS is the sibling: <a href="/en/blog/video-transcription-software">video transcription software</a>. <a href="/en/download">HyperWhisper</a> runs the pipeline on Mac, Windows, and Linux. It does not join the call, and it does not label speakers.</p>

<p><a href="/en/download">Download HyperWhisper</a> — free desktop app, local models, no account. Keep cloud modes off when the recording must stay on the computer.</p>

<h2>The job: speech out of a recording, into clean text</h2>

<p>A raw transcript is a word stream. A useful transcript is punctuation, names spelled right, filler gone if you asked for that, and a layout you can paste into notes or a doc. Those are separate steps. HyperWhisper’s <a href="/docs/transcription-modes">modes</a> store one engine, one language, and one cleanup preset so you can run the same file as a meeting summary or as raw text without re-importing.</p>

<table>
  <thead>
    <tr>
      <th>Recording</th>
      <th>What usually goes wrong</th>
      <th>What to run</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Meeting / standup</td>
      <td>Crosstalk, “um,” action items buried in chat</td>
      <td><strong>Meeting</strong> preset (decisions and action items). Proofread. No speaker labels</td>
    </tr>
    <tr>
      <td>Interview</td>
      <td>Names, product spellings, a quiet guest</td>
      <td>Vocabulary for names. <strong>Hyper</strong> or <strong>Note</strong>. Play back in History</td>
    </tr>
    <tr>
      <td>Lecture / webinar</td>
      <td>Jargon, a lapel mic plus slides</td>
      <td>Vocabulary for course terms. Local model if the class must stay private</td>
    </tr>
    <tr>
      <td>Podcast</td>
      <td>Two mics mixed down, show notes to write</td>
      <td><strong>Note</strong> for headings; copy into the CMS. Not an SRT exporter</td>
    </tr>
    <tr>
      <td>Screen recording</td>
      <td>System audio plus a laptop mic</td>
      <td>On a Mac or Windows, pick the <code>.mov</code>. On Linux, extract audio first</td>
    </tr>
  </tbody>
</table>

<p>HyperWhisper does <strong>not</strong> attach speaker labels. A two-person interview lands as one stream. If you need “who spoke when,” that is a different product — see <a href="/en/blog/speaker-diarization">speaker diarization</a>. This workflow still gets you a first draft you can split by hand while you listen.</p>

<h2>Import the file, then pick a mode</h2>

<p>Put the recording on disk. Open <a href="/docs/file-transcription">Transcribe File</a> and choose the mode for this pass — the submenu does not change your default dictation mode.</p>

<ul>
  <li><strong>macOS 14.6+</strong> — menu bar → Transcribe File, or Finder Open With → HyperWhisper. Video: <code>.mp4</code>, <code>.mov</code>, <code>.m4v</code> (audio extracted on the Mac). Audio: <code>.wav</code>, <code>.mp3</code>, <code>.m4a</code>, <code>.aiff</code>, <code>.ogg</code>, <code>.flac</code>. Not WebM.</li>
  <li><strong>Windows 10/11</strong> — tray → Transcribe File. Video: <code>.mp4</code>, <code>.mov</code>, <code>.m4v</code> (audio extracted on the PC). Audio: <code>.wav</code>, <code>.mp3</code>, <code>.m4a</code>, <code>.flac</code>, <code>.aiff</code>. Not WebM.</li>
  <li><strong>Linux</strong> (Ubuntu 22.04+ / Debian 12+, amd64) — tray → Transcribe file. Audio: <code>.wav</code>, <code>.mp3</code>, <code>.m4a</code>, <code>.flac</code>, <code>.ogg</code>, <code>.webm</code>. Video not documented: extract first. <a href="/en/linux">Linux install</a>.</li>
</ul>

<p>Local models have no file-size limit. HyperWhisper Cloud is 128 MB on the audio about to upload (some engines smaller). For a long workshop video, stay local. Full format table: <a href="/en/blog/video-transcription-software">video transcription software</a>. Generic three-step import: <a href="/en/blog/how-to-transcribe-audio-to-text">how to transcribe audio to text</a>.</p>

<h2>Custom vocabulary for names, products, and jargon</h2>

<p>General recognizers guess common words. Interviews fail on surnames; lectures fail on the course’s own terms; podcasts fail on the show’s product names. Built-in OS dictation will not learn them. Add them in <a href="/docs/vocabulary">custom vocabulary</a> before you run the file — or add them and retry the same History entry.</p>

<ul>
  <li><strong>Recognition hints</strong> (no replacement) — bias the engine toward the spelling you typed. Cloud providers that support keywords get them (limits differ; Deepgram and HyperWhisper Cloud keep the first 100). On-device, local Whisper on macOS can send hints as an <code>initial_prompt</code> for recordings of 30 seconds or less; Apple Speech uses native biasing; Parakeet and Nemotron on macOS and Windows match hints by sound.</li>
  <li><strong>Text replacements</strong> — after transcription (and after any AI cleanup), a word-boundary replace. “eta” does not hit “metadata.” Replacements run on macOS, Windows, and Linux.</li>
</ul>

<p>Paste a list, one term per line, if you are seeding a guest list or a glossary. Entries stay on the device. They apply to the raw transcript and to any cleanup pass.</p>

<h2>Post-processing modes for a readable draft</h2>

<p>Each <a href="/docs/transcription-modes">mode</a> stores one engine and one cleanup preset. For a recording:</p>

<ul>
  <li><strong>Hyper</strong> (recommended) — general dictation; punctuation and light grammar; keeps your words. First pass on an interview or lecture.</li>
  <li><strong>Meeting</strong> — long recordings; pulls decisions and action items from the transcript. Still one speaker stream.</li>
  <li><strong>Note</strong> — headings and bullets. Lectures, webinar recaps, podcast show notes.</li>
  <li><strong>Mail / Message</strong> — layout for those jobs if you are turning a voice memo into an email, not a file archive.</li>
  <li><strong>Custom</strong> — your own instructions (“format as timestamped outline,” “keep quotes, drop filler”).</li>
  <li><strong>AI post-processing Off</strong> — raw transcript. “New line” / “new paragraph” still insert a paragraph break.</li>
</ul>

<p>Cloud cleanup sends the <em>transcript</em> to the language-model provider you chose. For a private interview, leave it off, or use local <strong>Gemma 4</strong> cleanup on-device (Apple Silicon on Mac; Windows and Linux via the local LLM runtime). You can run a second mode on the same file from History without a new import.</p>

<h2>Keep the recording on the device while you clean it up</h2>

<p>After you download a local model (Parakeet, Whisper, Nemotron, Qwen3 ASR, or Apple Speech on a Mac), Transcribe File does not send the audio. That is the path for client interviews, internal meetings, and lectures you are not allowed to upload. Cloud and BYOK paths send the soundtrack off-device — leave them off when that is the rule. Optional Cloud credits start at $5 if a noisy file may leave the machine. There is no HyperWhisper subscription. Local transcription needs no account. Catalog: <a href="/docs/models">models</a>.</p>

<p>If Voice Activity Detection is on, imported files of 30 seconds or longer are trimmed of leading and trailing silence before transcription (macOS and Linux). HyperWhisper keeps the original audio in History so you can compare. Windows local Parakeet and Qwen3 ASR run VAD internally for chunking.</p>

<h2>Proofread, then export by copying</h2>

<ol>
  <li>Confirm Model Library shows an on-device engine if the file must stay local.</li>
  <li>Wait for History. Play the audio. On macOS, edit in place. On Windows, copy — the History text area is read-only in the current release.</li>
  <li>Fix names and “not” / “now” substitutions against the recording. Overall fluency is not a correct proper noun.</li>
  <li>If you need captions (SRT/VTT) or a PDF, paste into a tool that writes those. HyperWhisper copies text. It does not export subtitle files.</li>
</ol>

<p>macOS 14.6+, Windows 10/11, Ubuntu 22.04+ or Debian 12+ (amd64). 8 GB of RAM is recommended. Unlimited local transcription, no account.</p>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux. Import the recording, add the names you care about, pick Meeting or Note, and copy the draft — then proof it.</p>

<h2>FAQ</h2>

<h3>What is video audio transcription?</h3>
<p><strong>Video audio transcription</strong> is taking the speech in a video or audio recording and turning it into text you can search, quote, and edit. It is the workflow. Choosing an engine and a privacy model is <a href="/en/blog/video-transcription-software">video transcription software</a>.</p>

<h3>How do I transcribe audio from video?</h3>
<p>On a Mac and on Windows, Transcribe File extracts audio from <code>.mp4</code>, <code>.mov</code>, and <code>.m4v</code>. On Linux, extract the audio first, then Transcribe File. Add vocabulary, pick a mode, copy from History.</p>

<h3>Can I keep meetings and interviews off the cloud?</h3>
<p>For the speech step, yes: download a local model and leave HyperWhisper Cloud and cloud post-processing off. That is not a signed BAA and not a meeting-bot workspace.</p>

<h3>Does this label speakers or write captions?</h3>
<p>No. HyperWhisper returns one text stream and a clipboard copy. Speaker labels and SRT/VTT are other products. You can still split the draft by hand while you listen in History.</p>
`;

export const videoAudioTranscription: BlogPost = {
  locale: "en",
  slug: "video-audio-transcription",
  frontMatter: {
    title: "Video Audio Transcription: Meetings to Text ({{YEAR}})",
    description:
      "Transcribe audio from video: meetings, interviews, lectures, podcasts. Audio and video transcription with modes and custom vocabulary.",
    date: "2026-12-27T16:00:00.000Z",
    tags: ["Transcription", "Meetings", "Vocabulary", "Workflow"],
    slug: "video-audio-transcription",
  },
  content: "",
  html,
};

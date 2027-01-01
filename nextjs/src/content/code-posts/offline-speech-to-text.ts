import type { BlogPost } from "@/src/content/blog";

// HyperWhisper facts: /docs/models, /docs/system-requirements,
// /docs/linux-installation, /docs/data-privacy, /docs/file-transcription,
// /en/linux, /en/download. Public apps are macOS 14.6+, Windows 10/11
// (x64 and ARM64), Linux Ubuntu 22.04+ / Debian 12+ amd64. iOS is a
// separate WIP app, not on the App Store from this repo. There is no
// public Android app. Local models: Whisper, Parakeet, Nemotron 3.5,
// Qwen3 ASR, Apple Speech (macOS). DirectML Parakeet is Windows x64.
// Transcribe File is not a meeting bot and does not attach speaker labels.
// Do not invent ratings, WER, or a C# SDK. Re-read those sources before
// editing a claim.
const html = `
<p><strong>Updated December 17, 2026.</strong> <strong>Offline speech to text</strong> runs on your machine: the audio stays on the device, and you do not need a network for the transcription step. That is what people mean by on-device, local, or private speech-to-text in {{YEAR}}. <a href="/en/download">HyperWhisper</a> does this with local models on Mac, Windows, and Linux. It is not an iPhone App Store app and not an Android app. This page compares offline options by platform, then points you at a crawlable download.</p>

<p><a href="/en/download">Download HyperWhisper</a> — free desktop app, local Whisper / Parakeet / other on-device models, no account.</p>

<h2>Offline speech to text by platform</h2>

<table>
  <thead>
    <tr>
      <th>Option</th>
      <th>Platform</th>
      <th>Offline / on-device?</th>
      <th>What it is for</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>HyperWhisper local models</td>
      <td>macOS 14.6+, Windows 10/11 (x64 and ARM64), Linux (Ubuntu 22.04+ or Debian 12+, amd64)</td>
      <td>Yes, after you download a model. Audio never leaves the device</td>
      <td>Dictation into any window, plus <a href="/docs/file-transcription">Transcribe File</a></td>
    </tr>
    <tr>
      <td>Apple Dictation / Apple Speech</td>
      <td>Mac, iPhone, iPad</td>
      <td>On-device for many languages, depending on hardware and Keyboard settings</td>
      <td>Built-in dictation. On a Mac, HyperWhisper can also use Apple Speech as a local engine</td>
    </tr>
    <tr>
      <td>Windows Voice Typing (Win+H)</td>
      <td>Windows 10 and 11</td>
      <td>Uses online speech recognition</td>
      <td>Quick voice typing in a text field. Not an offline path</td>
    </tr>
    <tr>
      <td>Windows 11 Voice Access</td>
      <td>Windows 11</td>
      <td>Designed as an on-device accessibility feature</td>
      <td>Hands-free control plus dictation</td>
    </tr>
    <tr>
      <td>Gboard / Android speech-to-text</td>
      <td>Android</td>
      <td>Offline language packs are available for some languages</td>
      <td>Phone keyboard. HyperWhisper is not an Android app</td>
    </tr>
    <tr>
      <td>Cloud meeting apps</td>
      <td>Browser or a bot in Zoom / Meet / Teams</td>
      <td>No. Audio is sent to a vendor</td>
      <td>Shared call notes. Not local transcription, and not what HyperWhisper is</td>
    </tr>
  </tbody>
</table>

<p>Local transcription is a hardware trade: you pay in RAM, disk, and battery instead of a per-minute invoice. Start with a small model. Move up only if the machine stays responsive. Model sizes and language lists: <a href="/docs/models">Whisper and Parakeet models</a>.</p>

<h2>HyperWhisper local models (Mac, Windows, Linux)</h2>

<p>HyperWhisper is free and open source under Apache-2.0. Local transcription needs no account. Press a shortcut, speak, and the text is pasted at the cursor. You can also import a recording with Transcribe File. After a model is on disk, that path works offline. Cloud models are a separate, optional path and are generally more accurate; they need a network. Optional HyperWhisper Cloud credits start at $5; unused credits expire after 12 months. There is no HyperWhisper subscription.</p>

<p>On-device engines the app actually ships (from <a href="/docs/models">the model library</a>):</p>

<ul>
  <li><strong>Whisper</strong> — Tiny (78 MB) through Large v3 (3.1 GB), 101 languages. The universal fallback, including CPU-only machines. On Windows, Whisper is x64; Windows 11 ARM64 can run Whisper, Windows 10 ARM64 cannot.</li>
  <li><strong>NVIDIA Parakeet</strong> — fastest accurate on-device English (V2) and European multilingual (V3). Runs on macOS, Windows (x64 and ARM64), and Linux. On Windows x64, Parakeet uses DirectML (NVIDIA, AMD, Intel) with CPU fallback; ARM64 is CPU.</li>
  <li><strong>NVIDIA Nemotron 3.5</strong> and <strong>Qwen3 ASR</strong> — extra multilingual on-device options. Language lists differ by platform; read the library on your machine.</li>
  <li><strong>Apple Speech</strong> — macOS only, no download. Fastest private start on a Mac.</li>
</ul>

<p>Linux is a first-class desktop: Ubuntu 22.04+ or Debian 12+ on amd64. Install steps: <a href="/en/linux">HyperWhisper on Linux</a> and <a href="/docs/linux-installation">Linux installation</a>.</p>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux. Pick a local model in Model Library. That is the on-device, private speech-to-text path.</p>

<h2>Android, iPhone, C#, and offline meetings</h2>

<p>Searchers often want <strong>Android speech to text offline</strong>, a <strong>C# speech to text offline</strong> library, or <strong>AI meeting transcription software that works offline</strong>. Honest answers:</p>

<ul>
  <li><strong>Android.</strong> Use Gboard (or the system speech pack) and download an offline language. HyperWhisper does not ship a public Android app. Export audio to a computer if you want HyperWhisper’s local models.</li>
  <li><strong>iPhone / iPad.</strong> Apple Dictation can run on-device for many languages. HyperWhisper is not on the App Store. Same computer path as Android: export the file, then Transcribe File.</li>
  <li><strong>C# / .NET.</strong> HyperWhisper’s Windows app is a .NET 10 desktop program, not a NuGet speech SDK. If you are writing C# yourself, that is a different job (Windows Speech SDK, or a library such as Whisper.net). If you want a Windows dictation app that already runs local models, <a href="/en/download?platform=windows">download HyperWhisper for Windows</a>.</li>
  <li><strong>Meetings.</strong> HyperWhisper is dictation plus file import. It does not join Zoom, Meet, or Teams, and it does not attach speaker labels. For an offline meeting transcript, record locally, then Transcribe File. For “who spoke when,” see <a href="/en/blog/speaker-diarization">speaker diarization</a> — HyperWhisper does not do that.</li>
</ul>

<p>Desktop software with no phones: <a href="/en/blog/free-speech-to-text-software">free speech to text software</a>. Phone keyboards: <a href="/en/blog/free-speech-to-text-app">free speech to text app</a>. On-device Mac dictation vs Apple Dictation: <a href="/en/blog/mac-voice-dictation-software">best dictation software for Mac</a>.</p>

<h2>FAQ</h2>

<h3>What is offline speech to text?</h3>
<p>Speech recognition that runs on the device. The audio does not need to go to a vendor for the transcription step. On-device, local, and private speech-to-text are the same idea when the model is actually local.</p>

<h3>Does HyperWhisper keep everything on the device?</h3>
<p>Local models do. After you download Whisper, Parakeet, Nemotron, Qwen3 ASR, or use Apple Speech on a Mac, audio stays on the machine. HyperWhisper Cloud and bring-your-own-key providers send audio off the device; turn those off if the boundary is “never leave this computer.” Details: <a href="/docs/data-privacy">data privacy</a>.</p>

<h3>Is there offline speech to text on Android?</h3>
<p>Yes, in the phone keyboard (Gboard and similar), with offline language packs. HyperWhisper is not an Android app. Use the phone’s offline pack, or export audio and transcribe it on a computer.</p>

<h3>Can I run offline speech to text from C#?</h3>
<p>HyperWhisper is not a C# library. It is a Windows desktop app written in C# / WPF on .NET 10. For an app you can install, use the Windows download. For your own C# code, use a speech SDK or an open Whisper binding — that is outside this product.</p>

<h3>Does offline AI meeting transcription work in HyperWhisper?</h3>
<p>Not as a meeting bot. Record the meeting yourself, then Transcribe File with a local model. There are no speaker labels and no Zoom/Teams bot. That is still local transcription of a file.</p>

<h3>Which local model should I download first?</h3>
<p>English dictation: Parakeet V2. Mixed European languages: Parakeet V3. Broadest language coverage: Whisper (Small is the usual balance; Large v3 if the machine can hold 3.1 GB). Chinese, Japanese, Korean, or Arabic offline on a Mac: Nemotron 3.5 Multilingual. Full table: <a href="/docs/models">models</a>.</p>
`;

export const offlineSpeechToText: BlogPost = {
  locale: "en",
  slug: "offline-speech-to-text",
  frontMatter: {
    title: "Offline Speech to Text: On-Device, Private",
    description:
      "Offline, private, on-device speech to text for Mac, Windows, and Linux. Audio stays on the device. Compare local options by platform.",
    date: "2026-12-17T16:00:00.000Z",
    tags: ["Offline speech to text", "Local transcription", "On-device"],
    slug: "offline-speech-to-text",
  },
  content: "",
  html,
};

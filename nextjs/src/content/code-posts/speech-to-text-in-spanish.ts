import type { BlogPost } from "@/src/content/blog";

// Spanish language coverage is from /docs/models and /docs/language-detection
// (Parakeet V3 includes Spanish on Mac, Windows, and Linux; Nemotron 3.5 Latin
// on macOS lists Spanish; Whisper multilingual; Qwen3 ASR includes Spanish;
// Cloud Highest / ElevenLabs Scribe v2 is the documented pick for accents).
// The language picker has Spanish, not dialect variants (Mexican, Castilian,
// Rioplatense). iOS transcribes with HyperWhisper Cloud. File transcription
// docs have no iOS tab. Re-read those pages before editing a claim.
const html = `
<p><strong>Updated November 29, 2026.</strong> <strong>Spanish speech to text</strong> is dictation or file transcription in Spanish: you speak, the app writes. On a Mac, Windows PC, or Linux machine, <a href="/en/download">HyperWhisper</a> does that with on-device models that list Spanish (Parakeet V3, Whisper, Qwen3 ASR, and on macOS Nemotron Latin) or with HyperWhisper Cloud. On iPhone, Apple Dictation is built in; HyperWhisper's iOS app transcribes Spanish through HyperWhisper Cloud. The language picker has Spanish. It does not have separate Mexican, Castilian, or Rioplatense models.</p>

<h2>Spanish speech to text compared</h2>

<table>
  <thead>
    <tr>
      <th>Option</th>
      <th>Where</th>
      <th>Spanish</th>
      <th>Offline?</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>HyperWhisper (local)</td>
      <td>Mac, Windows, Linux</td>
      <td>Parakeet V3, Whisper, Qwen3 ASR; Nemotron Latin on macOS</td>
      <td>Yes, after you download the model</td>
    </tr>
    <tr>
      <td>HyperWhisper Cloud</td>
      <td>Mac, Windows, Linux, and the iOS app</td>
      <td>Spanish in the language picker; Highest tier is the documented pick for accents</td>
      <td>No — audio is uploaded</td>
    </tr>
    <tr>
      <td>Apple Dictation</td>
      <td>iPhone, iPad, Mac</td>
      <td>Add Spanish in Keyboard settings; confirm the list on your device</td>
      <td>On-device for many languages, depending on hardware and settings</td>
    </tr>
    <tr>
      <td>Windows voice typing (Win+H)</td>
      <td>Windows 10 and 11</td>
      <td>Confirm the language pack on your PC</td>
      <td>Uses online speech recognition</td>
    </tr>
  </tbody>
</table>

<h2>Dictate Spanish on a Mac</h2>

<p>For short notes, turn on Apple Dictation in System Settings → Keyboard, add Spanish, and speak into any text field. Apple documents on-device processing for many languages; read the text under Dictation on your Mac.</p>

<p>For app-wide dictation with a model you choose, install <a href="/en/download">HyperWhisper</a> (macOS 14.6+, Apple Silicon or Intel):</p>

<ol>
  <li>Open <strong>Modes</strong>, set <strong>Language</strong> to Spanish (or keep Automatic only on long, one-language recordings — short clips with auto-detect are unreliable). Details: <a href="/docs/language-detection">Language &amp; Detection</a>.</li>
  <li>Pick a Spanish-capable local model in the <a href="/docs/models">model library</a>, or HyperWhisper Cloud if the audio may leave the Mac.</li>
  <li>Press the shortcut, speak Spanish, and the text is pasted at the cursor.</li>
</ol>

<p>Local Spanish options on macOS: <strong>NVIDIA Parakeet V3</strong> (25 European languages, including Spanish), <strong>Nemotron 3.5 (Latin)</strong> (English, Spanish, French, Italian, Portuguese, German), <strong>Whisper</strong> (multilingual, Tiny through Large v3), and <strong>Qwen3 ASR</strong>. Parakeet V2 and Whisper <code>.en</code> variants are English-only — do not use them for Spanish. Add names and product terms in <a href="/docs/vocabulary">custom vocabulary</a>.</p>

<h2>Dictate and transcribe Spanish on Windows</h2>

<p>Windows voice typing (Win+H) is the built-in option. Confirm that Spanish is installed in Windows language settings before you rely on it. It uses online speech recognition.</p>

<p>HyperWhisper on Windows 10/11 (x64 or ARM64) uses the same Spanish language in the mode editor. Local Spanish models: <strong>Parakeet V3</strong> (26 European languages, including Spanish; the Windows/Linux list also has Catalan and Basque, which macOS Parakeet V3 does not), <strong>Whisper</strong>, and <strong>Qwen3 ASR 0.6B</strong> (Spanish is on that 11-language list). The Windows Nemotron 3.5 streaming model is a different checkpoint (English and Japanese in the docs) — it is not the macOS Latin model, so do not pick it for Spanish. For a recording you already have, use <a href="/docs/file-transcription">Transcribe File</a> (Windows accepts <code>.wav</code>, <code>.mp3</code>, <code>.m4a</code>, <code>.flac</code>, <code>.aiff</code>, and video: <code>.mp4</code>, <code>.mov</code>, <code>.m4v</code>).</p>

<h2>Spanish speech to text on iPhone</h2>

<p>For messages, use Apple Dictation: Settings → General → Keyboard → Enable Dictation, then add Spanish. The microphone on the keyboard is the everyday path. Confirm the language list on the phone.</p>

<p>HyperWhisper's iOS app records on the iPhone (Live Activity on iOS 16.1+) and transcribes with <strong>HyperWhisper Cloud</strong>. There is no on-device Whisper or Parakeet on iPhone. Set the mode language to Spanish so the upload includes that locale. Vocabulary can sync with a Mac over iCloud. The public <a href="/en/download">download page</a> ships the Mac, Windows, and Linux builds; those are the apps with local Spanish models.</p>

<p>File import is documented for Mac, Windows, and Linux, not for iOS. To transcribe a Spanish recording you already have, put it on the computer and use Transcribe File. Walkthrough: <a href="/en/blog/how-to-transcribe-audio-to-text">how to transcribe audio to text</a>.</p>

<h2>Accents, dialects, and related languages</h2>

<p>HyperWhisper's picker lists <strong>Spanish</strong>. It does not list Mexican Spanish, Castilian Spanish, Caribbean Spanish, or Rioplatense as separate engines. Do not expect a dialect switch. What the docs do say:</p>

<ul>
  <li><strong>Accents and noisy audio:</strong> HyperWhisper Cloud <strong>Highest</strong> (ElevenLabs Scribe v2) is the documented pick for accents, background noise, and technical vocabulary.</li>
  <li><strong>Local Spanish:</strong> Parakeet V3, Nemotron Latin (macOS), Whisper, and Qwen3 ASR. Cloud models are generally more accurate than local ones on difficult audio.</li>
  <li><strong>Catalan and Basque:</strong> these are not Spanish dialects. They appear on Parakeet V3 for Windows and Linux only, not on macOS Parakeet V3. Use Whisper or a cloud model when you need the same coverage on every platform.</li>
  <li><strong>Mixed Spanish–English:</strong> HyperWhisper does not document a Spanglish mode. Put English product names in custom vocabulary, and prefer a cloud model if you switch languages in one recording. Auto-detect is unreliable when the language changes mid-clip.</li>
</ul>

<p>AssemblyAI's medical models list English, German, Spanish, and French. Deepgram's medical models are English only. Use those only if you already need a medical-tuned engine; they are not the default Spanish dictation path.</p>

<h2>Which Spanish model to pick</h2>

<table>
  <thead>
    <tr>
      <th>If you need</th>
      <th>Use</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Private, offline Spanish on a Mac</td>
      <td>Parakeet V3 or Nemotron Latin; Whisper if you want one family on every machine</td>
    </tr>
    <tr>
      <td>Private, offline Spanish on Windows or Linux</td>
      <td>Parakeet V3 or Whisper (not the Windows Nemotron streaming model)</td>
    </tr>
    <tr>
      <td>Accents, noise, or jargon</td>
      <td>HyperWhisper Cloud Highest (ElevenLabs Scribe v2)</td>
    </tr>
    <tr>
      <td>Spanish on iPhone</td>
      <td>Apple Dictation for messages; HyperWhisper iOS via Cloud for the HyperWhisper app</td>
    </tr>
    <tr>
      <td>The same local coverage on Mac, Windows, and Linux</td>
      <td>Whisper (101 languages)</td>
    </tr>
  </tbody>
</table>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux, set the mode language to Spanish, and dictate. Related: <a href="/en/blog/best-voice-to-text-app">best voice to text app</a>, <a href="/en/blog/mac-voice-dictation-software">best dictation app for Mac</a>, <a href="/en/blog/best-dictation-software-for-windows">Windows dictation</a>.</p>

<h2>FAQ</h2>

<h3>What is Spanish speech to text?</h3>
<p>Speech recognition that writes Spanish. Dictation fills the app in front of you. File transcription turns a recording into a transcript. Spanish speech recognition is the same job under a different search term.</p>

<h3>Does HyperWhisper support Spanish?</h3>
<p>Yes. Spanish is a popular language at the top of the picker. Local: Parakeet V3, Whisper, Qwen3 ASR, and Nemotron Latin on macOS. Cloud: any Cloud engine that lists Spanish; Highest is the documented pick for accents. On iPhone, HyperWhisper uses Cloud only.</p>

<h3>Can I dictate Spanish offline?</h3>
<p>On Mac, Windows, and Linux, yes — download a Spanish-capable local model. On iPhone, HyperWhisper uploads to HyperWhisper Cloud. Apple Dictation can run on-device for many languages; check Keyboard settings on the phone.</p>

<h3>Which model is best for a Spanish accent?</h3>
<p>HyperWhisper Cloud Highest (ElevenLabs Scribe v2), per the <a href="/docs/models">models</a> and <a href="/docs/choosing-a-provider">providers</a> docs. Local Parakeet V3 and Whisper still transcribe Spanish; they are the privacy path, not the accent-specialist path. There is no Mexican-vs-Spain model switch.</p>
`;

export const speechToTextInSpanish: BlogPost = {
  locale: "en",
  slug: "speech-to-text-in-spanish",
  frontMatter: {
    title: "Spanish Speech to Text ({{YEAR}})",
    description:
      "Spanish speech to text and Spanish speech recognition on Mac, Windows, and iPhone. Dictation, accents, and which HyperWhisper models support Spanish.",
    date: "2026-11-29T11:00:00.000Z",
    tags: ["Spanish speech to text", "Spanish dictation", "Spanish transcription"],
    slug: "speech-to-text-in-spanish",
  },
  content: "",
  html,
};

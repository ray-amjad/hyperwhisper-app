import type { BlogPost } from "@/src/content/blog";

// Accuracy is not a single published WER. HyperWhisper does not publish a
// product WER (speech-to-text-accuracy.ts). Qualitative rankings from
// docs/models.mdx: cloud generally more accurate than local; Cloud Highest
// tier = ElevenLabs Scribe v2 (accents, noisy audio, technical vocabulary);
// local: Whisper Large v3 highest Whisper checkpoint; Parakeet fastest
// accurate on-device English; Nemotron 3.5 best on-device accuracy on macOS;
// Whisper Small best balance. Custom vocabulary + replacements:
// docs/vocabulary.mdx. Modes / post-processing: transcription-modes.mdx;
// local Gemma 4: models.mdx. Mic 6–12 inches, dedicated mic, VAD:
// hallucinations.mdx, voice-activity-detection.mdx. OS vs Dragon:
// best-dictation-software.ts (Apple Dictation, Win+H, Voice Access, Dragon
// Professional v16 — no invented prices). Platforms: system-requirements.mdx.
// Do not copy catalog WER percentages or invent competitor prices.
const html = `
<p><strong>Updated December 25, 2026.</strong> <strong>Most accurate dictation software</strong> is not a leaderboard trophy. Accuracy is the text you actually get on <em>your</em> names, jargon, and microphone — then whether that text is formatted well enough to keep. The people searching <strong>accurate dictation software</strong>, “which dictation app has the most accurate transcription for technical vocabulary,” and “voice dictation tools that support custom vocabulary and names” are asking the same four questions: which model, which word list, which cleanup pass, and how the mic is set up. <a href="/en/download">HyperWhisper</a> is a desktop dictation app for Mac, Windows, and Linux that lets you choose those four, including on-device models so the recording never leaves the computer. It does not publish a product Word Error Rate.</p>

<p><a href="/en/download">Download HyperWhisper</a> — free desktop app, local models, no account. Optional cloud engines when the recording may leave the machine.</p>

<h2>What actually determines dictation accuracy</h2>

<p>A marketing “% accurate” without a named test set is not a measurement. Researchers score <strong>Word Error Rate</strong> on aligned transcripts; HyperWhisper does not publish one. Score any candidate on your own audio. The method: <a href="/en/blog/speech-to-text-accuracy">speech to text accuracy</a>.</p>

<p>In practice, four controls move the error rate more than swapping brands:</p>

<table>
  <thead>
    <tr>
      <th>Control</th>
      <th>What it changes</th>
      <th>Where to set it in HyperWhisper</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Model (local vs cloud)</td>
      <td>How well the engine hears accents, noise, and rare terms — and where the audio goes</td>
      <td><a href="/docs/models">Model Library</a> / the mode’s transcription source</td>
    </tr>
    <tr>
      <td>Custom vocabulary and names</td>
      <td>Whether “Kubernetes,” client surnames, and SKUs survive as those words</td>
      <td><a href="/docs/vocabulary">Vocabulary</a> (hints and replacements)</td>
    </tr>
    <tr>
      <td>Post-processing mode</td>
      <td>Punctuation, capitalization, and layout after the raw transcript</td>
      <td><a href="/docs/transcription-modes">Modes</a> (Hyper, Mail, Note, Code, Custom; or Off)</td>
    </tr>
    <tr>
      <td>Microphone and VAD</td>
      <td>Whether the engine hears you, or the keyboard and the silence around you</td>
      <td>Mic 6–12 inches; <a href="/docs/voice-activity-detection">VAD</a> trims long recordings</td>
    </tr>
  </tbody>
</table>

<h2>Model selection: on-device local vs cloud</h2>

<p>Docs are explicit: there is no “best” model for all conditions. On-device models are the privacy and offline choice. Cloud models are generally more accurate on accents, background noise, and technical vocabulary. Pick the trade yourself in Model Library. The <a href="/en/choosing-a-model">choose a model</a> calculator ranks the current lineup from the same catalogs; this page does not repeat third-party WER percentages.</p>

<p>On-device engines HyperWhisper ships (after you download them, audio stays on the device):</p>

<ul>
  <li><strong>NVIDIA Parakeet</strong> — fastest accurate on-device English (V2) and European multilingual (V3). macOS, Windows (x64 and ARM64), Linux.</li>
  <li><strong>Whisper Large v3</strong> (3.1 GB, 101 languages) is the highest-accuracy on-device Whisper checkpoint. <strong>Large v3 Turbo</strong> is near-Large and faster. <strong>Small</strong> (488 MB) is the usual balance; Tiny is 78 MB. Universal fallback, including CPU-only machines. On Windows, Whisper is x64 (Windows 11 ARM64 can run it; Windows 10 ARM64 cannot).</li>
  <li><strong>NVIDIA Nemotron 3.5</strong> — documented as the best on-device accuracy and the broadest offline language coverage on macOS (including Chinese, Japanese, Korean, Arabic on the multilingual variant). Windows and Linux ship a different streaming variant; read the library on your machine.</li>
  <li><strong>Qwen3 ASR</strong> — extra multilingual on-device option. Windows and Linux ship the 0.6B variant.</li>
  <li><strong>Apple Speech</strong> — macOS only, no download. Fastest private start on a Mac.</li>
</ul>

<p>HyperWhisper Cloud is the no-key hosted path. The documented <strong>Highest</strong> tier is <strong>ElevenLabs Scribe v2</strong>, called out for accents, noisy audio, and technical vocabulary. High and Medium tiers (Grok STT, Microsoft MAI-Transcribe, Gemini, AssemblyAI, Deepgram Nova-3, Groq Whisper, and others) are listed on <a href="/docs/models">models</a>. Bring-your-own-key sends audio to that provider under their terms. Optional Cloud credits start at $5; unused credits expire after 12 months. There is no HyperWhisper subscription. Local transcription needs no account.</p>

<p>Use a local model when the recording must not leave the computer. Use a cloud engine when you will accept that upload for a noisy file or a dense jargon pass. Mixing them by mode is the point of the library.</p>

<h2>Custom vocabulary and names for technical terms</h2>

<p>General recognizers guess common words. Domain dictation fails on product names, people, and abbreviations — exactly the “custom vocabulary and names” query. HyperWhisper does not ship a bundled medical or legal lexicon. You maintain the list.</p>

<p>Two entry types, from <a href="/docs/vocabulary">custom vocabulary</a>:</p>

<ul>
  <li><strong>Recognition hints</strong> (no replacement) — bias the engine toward the spelling you typed. Cloud providers that support keywords get them (limits differ; Deepgram and HyperWhisper Cloud keep the first 100). On-device, local Whisper on macOS can send hints as an <code>initial_prompt</code> for recordings of 30 seconds or less; Apple Speech uses native biasing; Parakeet and Nemotron on macOS and Windows match hints by sound.</li>
  <li><strong>Text replacements</strong> — after transcription (and after any AI cleanup), a word-boundary replace. “eta” does not hit “metadata.” Symbols such as <code>C++</code>, <code>C#</code>, and <code>.NET</code> match as whole words. Replacements run on macOS, Windows, and Linux.</li>
</ul>

<p>Add the terms you actually say: library names, API paths, colleague surnames, client spellings. A better model on an empty list will still invent “cube or net ease.”</p>

<h2>Post-processing modes for punctuation and formatting</h2>

<p>Raw speech-to-text is a word stream. Readable dictation is punctuation, capitals, and paragraphs. Each <a href="/docs/transcription-modes">mode</a> stores one engine, one language, and one cleanup preset:</p>

<ul>
  <li><strong>Hyper</strong> (recommended) — general dictation; punctuation and light grammar; keeps your words.</li>
  <li><strong>Mail / Note / Message / Meeting</strong> — layout for those jobs.</li>
  <li><strong>Code</strong> — spoken symbols to syntax; no automatic capitalization.</li>
  <li><strong>Custom</strong> — your own instructions.</li>
  <li><strong>AI post-processing Off</strong> — raw transcript. “New line” / “new paragraph” still insert a paragraph break.</li>
</ul>

<p>Cloud cleanup sends the <em>transcript</em> (not necessarily the audio) to the language-model provider you chose. Local <strong>Gemma 4</strong> models clean the text on-device after you download them (Apple Silicon on Mac; Windows and Linux via the local LLM runtime). For a private draft, leave cloud post-processing off, or use local Gemma.</p>

<h2>Microphone and VAD setup</h2>

<p>A frontier cloud model on a laptop mic still hears the keyboard. HyperWhisper’s troubleshooting guide is concrete: microphone <strong>6–12 inches</strong> from the mouth; a USB or headset mic instead of the built-in one; input level high enough without clipping (about 50–75% on normal speech). On a Mac, Settings → Sound can raise microphone volume when a recording starts; Bluetooth users can keep the microphone warm to cut push-to-talk delay.</p>

<p><a href="/docs/voice-activity-detection">Voice Activity Detection</a> (Silero, on-device) trims silence on recordings of 30 seconds or more before transcription. It is on by default on macOS and Linux. Windows local Parakeet and Qwen3 ASR run VAD internally for chunking; there is no separate trim-file toggle. Less silence often means fewer hallucinations and a cleaner pass. It does not replace a closer mic.</p>

<h2>Honest trade-offs vs OS dictation, Dragon, and cloud-only tools</h2>

<table>
  <thead>
    <tr>
      <th>Option</th>
      <th>Accuracy controls you actually get</th>
      <th>Where audio goes</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Apple Dictation</td>
      <td>No custom vocabulary, no Whisper/Parakeet, no LLM cleanup. Stops after 30 seconds of silence. Fine for short general text</td>
      <td>On-device for many languages on Apple Silicon if Keyboard settings say so</td>
    </tr>
    <tr>
      <td>Windows voice typing (Win+H)</td>
      <td>Quick field dictation. Not a custom-vocabulary desk</td>
      <td>Online speech recognition. Not an offline path</td>
    </tr>
    <tr>
      <td>Windows 11 Voice Access</td>
      <td>Hands-free control plus dictation</td>
      <td>Designed as an on-device accessibility feature</td>
    </tr>
    <tr>
      <td>Dragon Professional v16</td>
      <td>High-volume Windows dictation with custom commands. Incumbent for all-day Windows drafting</td>
      <td>Desktop editions are typically on-device; confirm the SKU. No current Mac desktop edition on Nuance’s product page. Paid license — check Nuance for prices; this page does not invent one</td>
    </tr>
    <tr>
      <td>Cloud-only dictation / meeting apps</td>
      <td>Often strong on noise and jargon. You do not pick a local checkpoint</td>
      <td>Audio is uploaded. Wrong shape if the recording must not leave the machine</td>
    </tr>
    <tr>
      <td>HyperWhisper (local or cloud, your choice)</td>
      <td>Model library, custom vocabulary, modes, global hotkey into any app. You score it on your audio — no published product WER</td>
      <td>Local after download, or Cloud / BYOK if you turn those on</td>
    </tr>
  </tbody>
</table>

<p>Buyer round-up of apps (not an accuracy bake-off): <a href="/en/blog/best-dictation-software">best dictation software</a>. Dragon Professional’s current page: <a href="https://dragon.nuance.com/en-us/dragon-professional" rel="nofollow noopener" target="_blank">Nuance Dragon Professional</a>.</p>

<p>Press the global hotkey (default <kbd>⌥</kbd>+<kbd>Space</kbd> on Mac; <kbd>Ctrl</kbd>+<kbd>Alt</kbd> on Windows and Linux), speak, and the text is pasted at the cursor. Toggle, or enable push-to-talk. macOS 14.6+, Windows 10/11, Ubuntu 22.04+ or Debian 12+ (amd64). 8 GB of RAM is recommended. Unlimited local transcription, no account.</p>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux. Start with Parakeet V2 or Whisper Small locally; add vocabulary for the names you care about; move to a cloud engine only when the file may leave the machine.</p>

<h2>FAQ</h2>

<h3>What is the most accurate dictation software?</h3>
<p>The one that errors least on <em>your</em> terms and your mic, with a privacy boundary you accept. Cloud engines are generally more accurate than local ones and they leave the device. HyperWhisper does not publish a WER. Score it — or Dragon, or OS dictation — on a clip you own. See <a href="/en/blog/speech-to-text-accuracy">how accuracy is measured</a>.</p>

<h3>Which dictation app has the most accurate transcription for technical vocabulary?</h3>
<p>Look for custom vocabulary (hints and replacements) plus a model that is documented for jargon. In HyperWhisper, add the terms in Vocabulary; for a hosted pass, the Highest Cloud tier is ElevenLabs Scribe v2, documented for technical vocabulary. Local models stay private and are usually weaker on noise and rare terms.</p>

<h3>Do voice dictation tools support custom vocabulary and names?</h3>
<p>Some do. Built-in Apple Dictation and Win+H do not give you a maintained word list like a dedicated app. HyperWhisper’s Vocabulary workspace stores hints and replacements on the device and applies them to the raw transcript and to cleanup. Dragon Professional is the Windows incumbent with custom commands — confirm current editions with Nuance.</p>

<h3>Is local dictation less accurate than cloud?</h3>
<p>Usually, yes, on accents, noise, and dense jargon — that is the documented trade. Local is the path when audio must stay on the workstation. You can keep both: a local mode for private drafts, a cloud mode for a noisy file you are allowed to upload.</p>
`;

export const mostAccurateDictationSoftware: BlogPost = {
  locale: "en",
  slug: "most-accurate-dictation-software",
  frontMatter: {
    title: "Most Accurate Dictation Software ({{YEAR}})",
    description:
      "Most accurate dictation software in {{YEAR}}: model choice, custom vocabulary, post-processing, and mic setup. Local vs cloud vs Dragon.",
    date: "2026-12-25T18:00:00.000Z",
    tags: ["Dictation", "Accuracy", "Vocabulary", "Speech to text"],
    slug: "most-accurate-dictation-software",
  },
  content: "",
  html,
};

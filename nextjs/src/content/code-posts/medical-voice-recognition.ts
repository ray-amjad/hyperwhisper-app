import type { BlogPost } from "@/src/content/blog";

// HyperWhisper HIPAA / BAA / Medical Mode: privacy policy
// (nextjs/app/[locale]/legal/privacy-policy/page.tsx) and
// nextjs/src/content/docs/data-privacy.mdx. Local vs Cloud vs BYOK paths
// are from data-privacy.mdx. Platforms: system-requirements.mdx.
// Medical Mode is vocabulary/formatting only (transcription-modes.mdx;
// hipaa-compliant-transcription.ts). Dragon Medical One is a vendor-hosted
// clinical platform (medical-dragon-dictation-software.ts) — not an
// on-device recognizer. This page is buyer guidance, not a certification
// claim. HyperWhisper is not offered as HIPAA-compliant and does not sign
// a BAA. Do not invent accuracy numbers, ratings, or competitor prices.
const html = `
<p><strong>Updated December 23, 2026.</strong> <strong>Medical voice recognition</strong> — also searched as <strong>medical speech recognition</strong>, <strong>voice recognition healthcare</strong>, <strong>healthcare speech recognition</strong>, and <strong>on-device speech recognition for healthcare</strong> — is speech-to-text aimed at clinical language: HPIs, meds, letters, imaging impressions. The useful split is not “which engine is most accurate.” It is where the recording is processed: on the workstation, in a vendor cloud, or at a provider you already have a contract with. <a href="/en/download">HyperWhisper</a> can transcribe on-device on Mac, Windows, and Linux so the audio never leaves the computer. That is a location-of-audio fact, not a HIPAA certification. HyperWhisper, including HyperWhisper Cloud and Medical Mode, is <strong>not offered as HIPAA-compliant</strong> and does not sign a BAA.</p>

<p><a href="/en/download">Download HyperWhisper</a> — free desktop app, local models, no account. Keep cloud modes off when the recording must stay on the workstation.</p>

<h2>Local on-device vs cloud vs BYOK clinical voice recognition</h2>

<p>A homepage that says “HIPAA compliant” is not enough. Ask which product surface the claim covers, and whether the vendor will sign a BAA for that surface. HyperWhisper fails the BAA check on purpose. It can still be the tool you use for <em>on-device</em> dictation into software you already run, if that matches your own policy. It cannot be the vendor you point a hospital committee at for a covered transcription service. Full checklist: <a href="/en/blog/hipaa-compliant-transcription">HIPAA-compliant transcription</a>.</p>

<p>HyperWhisper has three transcription paths, documented in <a href="/docs/data-privacy">data privacy</a>:</p>

<table>
  <thead>
    <tr>
      <th>Path</th>
      <th>Where the audio goes</th>
      <th>What that means for a privacy review</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Local models (Whisper, Parakeet, Apple Speech Analyzer, Qwen3 ASR, Nemotron)</td>
      <td>Stays on the device after you download the model</td>
      <td>No speech vendor receives the recording for that transcription. Model files download from Hugging Face (IP and filenames, not audio). Apple Speech on macOS downloads language assets from Apple</td>
    </tr>
    <tr>
      <td>HyperWhisper Cloud</td>
      <td>HyperWhisper sends the audio to a backing provider (Deepgram, Groq, ElevenLabs, Grok, OpenAI, Gemini, AssemblyAI, Mistral, Soniox, Azure, Google, or Meta)</td>
      <td>A cloud vendor processes the audio. HyperWhisper does not store the audio on its own servers; edge servers process it in memory and delete it after the response. Provider retention and training terms vary. HyperWhisper does not sign a BAA</td>
    </tr>
    <tr>
      <td>Your own API key (BYOK)</td>
      <td>The device sends the audio directly to that provider</td>
      <td>You are using that provider’s account and terms. Opt-out of training is mostly your responsibility (Deepgram is the documented exception: the app sends <code>mip_opt_out=true</code>)</td>
    </tr>
  </tbody>
</table>

<p>If post-processing is on, the <em>transcript</em> also goes to the language-model provider you chose (HyperWhisper Cloud, a BYOK key, or a custom endpoint). Screen Text, when you turn it on for a mode, adds recognized on-screen text to that request; the screenshot itself stays on the device. Medical Mode only changes vocabulary and formatting. It does not create a BAA or a clinical documentation platform.</p>

<p>Use a local model, and leave cloud transcription and cloud post-processing off, when the recording must not leave the machine. That is the privacy-first setup. It is still not a HIPAA attestation. Confirm the current wording in the <a href="/en/legal/privacy-policy">privacy policy</a>.</p>

<h2>On-device speech recognition for healthcare</h2>

<p>Sending audio to a cloud speech API creates a business associate relationship when that audio is PHI. Keeping recognition on the workstation shrinks that third-party surface: there is no vendor cloud receiving the recording for the speech step. That can simplify a security review. It does <strong>not</strong> by itself make the workflow HIPAA-compliant. You still have the endpoint, the chart system, your policies, and any other service that later sees the text.</p>

<p>What on-device medical voice recognition actually is:</p>

<ul>
  <li><strong>A global hotkey that pastes into the field in front of you</strong> — browser EHR, letter, inbox, notes app. Not an ambient exam-room scribe. Not Dragon Medical One’s EHR command language.</li>
  <li><strong>Custom vocabulary you maintain</strong> — drug names, clinic phrases, clinician spellings. HyperWhisper does not ship a bundled medical lexicon.</li>
  <li><strong>Optional formatting</strong> — Medical Mode and mode prompts can reshape what you said. They do not certify the note.</li>
  <li><strong>Local engines after download</strong> — Whisper, Parakeet, and the other on-device models in the <a href="/docs/models">model library</a>. Cloud medical-tuned engines (Deepgram Nova Medical, AssemblyAI Medical domain, ElevenLabs Scribe v2 Medical with your own key) leave the device.</li>
</ul>

<p>HyperWhisper does not publish a product WER. Cloud engines are generally more accurate than local ones, and they leave the device. Score any candidate on your own notes; see <a href="/en/blog/speech-to-text-accuracy">speech to text accuracy</a>.</p>

<h2>Desktop dictation vs a clinical documentation platform</h2>

<table>
  <thead>
    <tr>
      <th>Job</th>
      <th>What you need</th>
      <th>What this page compares</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Speak into the note, letter, or inbox on this computer</td>
      <td>A global shortcut, any text field, ideally on-device</td>
      <td>HyperWhisper (Mac / Windows / Linux); Apple Dictation for short general text</td>
    </tr>
    <tr>
      <td>Managed clinical documentation in an EHR workflow</td>
      <td>A vendor that will sign a BAA, EHR voice skills, AutoText</td>
      <td>Dragon Medical One (confirm with Microsoft). Not a consumer dictation app</td>
    </tr>
    <tr>
      <td>Cloud speech API with a medical-tuned model</td>
      <td>A provider contract you already accept</td>
      <td>BYOK or HyperWhisper Cloud. Still not a HyperWhisper HIPAA product</td>
    </tr>
  </tbody>
</table>

<p>Dragon Medical One is Microsoft/Nuance’s vendor-hosted cloud speech for clinical documentation, sold as a per-user subscription. That is the hospital-committee product. Comparison (no invented prices or vendor accuracy percentages): <a href="/en/blog/medical-dragon-dictation-software">Dragon Medical One vs alternatives</a>. Mac-only: <a href="/en/blog/medical-dictation-software-mac">best medical dictation software for Mac</a>. Sample note language (fictional templates, not a compliance product): <a href="/en/blog/medical-dictation-examples">medical dictation examples</a>.</p>

<h2>How HyperWhisper handles medical voice recognition</h2>

<p>Press the global hotkey (default <kbd>⌥</kbd>+<kbd>Space</kbd> on Mac; <kbd>Ctrl</kbd>+<kbd>Alt</kbd> on Windows and Linux), speak, and the text is pasted where the cursor is. After you download a local model, audio stays on the device. Unlimited local transcription, no account. macOS 14.6+, Windows 10/11, Ubuntu 22.04+ or Debian 12+ (amd64). 8 GB of RAM is recommended.</p>

<p>Add drug names and clinic phrases in <a href="/docs/vocabulary">custom vocabulary</a>. Keep cloud transcription and cloud post-processing off when audio must stay on the workstation. It is not Voice Control, not an ambient scribe, and not a BAA’d clinical platform.</p>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux. For the BAA / local-vs-cloud checklist, see <a href="/en/blog/hipaa-compliant-transcription">HIPAA-compliant transcription</a>.</p>

<h2>FAQ</h2>

<h3>What is medical voice recognition?</h3>
<p>Speech-to-text used on clinical language — notes, letters, meds, imaging impressions. The product can be a desktop typer, a cloud clinical documentation platform, or an API. The privacy question is where the recording is processed, not the marketing category name.</p>

<h3>Is there on-device speech recognition for healthcare?</h3>
<p>Yes. Local models in <a href="/en/download">HyperWhisper</a> run on the Mac, Windows, or Linux workstation after you download them. Audio does not go to a speech vendor for that job. That is not a HIPAA certification, and HyperWhisper does not sign a BAA.</p>

<h3>Is HyperWhisper HIPAA compliant?</h3>
<p>No. HyperWhisper does not sign a BAA and is not offered as HIPAA-compliant or as fit for regulated clinical record keeping. Medical Mode is vocabulary and formatting only. Local models keep audio on the device after you download them. That is not a HIPAA certification.</p>

<h3>Does medical speech recognition need a BAA?</h3>
<p>If a third party processes PHI, a BAA is the usual contract. On-device recognition avoids sending that recording to a speech vendor. You still have to handle the endpoint, the record system, and any other party that later sees the note. If a cloud provider <em>does</em> process PHI for you, ask them for a BAA; do not assume a local-mode app covers that cloud path.</p>

<h3>How is this different from Dragon Medical One?</h3>
<p>Dragon Medical One is a managed clinical documentation companion with EHR voice skills and vendor-hosted cloud speech. Confirm a BAA with Microsoft. HyperWhisper is a desktop dictation app that pastes into the tools you already use. It is not a replacement for DMO’s command language, AutoText, or PowerMic Mobile workflow.</p>
`;

export const medicalVoiceRecognition: BlogPost = {
  locale: "en",
  slug: "medical-voice-recognition",
  frontMatter: {
    title: "Medical Voice Recognition: Private, Offline Options ({{YEAR}})",
    description:
      "Medical voice recognition and medical speech recognition: local on-device vs cloud. HyperWhisper is not HIPAA-compliant and does not sign a BAA.",
    date: "2026-12-23T18:00:00.000Z",
    tags: ["Medical", "Voice recognition", "HIPAA", "Privacy"],
    slug: "medical-voice-recognition",
  },
  content: "",
  html,
};

import type { BlogPost } from "@/src/content/blog";

// HyperWhisper HIPAA / BAA / Medical Mode: privacy policy
// (nextjs/app/[locale]/legal/privacy-policy/page.tsx) and
// nextjs/src/content/docs/data-privacy.mdx. Local vs Cloud vs BYOK paths
// are from data-privacy.mdx. Platforms: system-requirements.mdx.
// This page is buyer guidance, not a certification claim. HyperWhisper is
// not offered as HIPAA-compliant and does not sign a BAA. Re-read those
// sources before editing a claim.
const html = `
<p><strong>Updated December 1, 2026.</strong> <strong>HIPAA-compliant transcription</strong> is not a speech model. It is a workflow that handles protected health information (PHI) — the audio, the transcript, and every system that stores or transmits them — under HIPAA, usually with a Business Associate Agreement (BAA) when a vendor touches that data. The same bar applies if you searched <strong>HIPAA-compliant dictation software</strong>, <strong>HIPAA-compliant AI transcription</strong>, <strong>HIPAA-compliant speech to text</strong>, or <strong>HIPAA-compliant medical transcription</strong>. This page is a checklist of what to verify. It is not legal advice, and it does not certify any product.</p>

<p><a href="/en/download">HyperWhisper</a> can transcribe on-device so the recording never leaves the computer. That is a location-of-audio fact, not a HIPAA certification. HyperWhisper, including HyperWhisper Cloud and Medical Mode, is <strong>not offered as HIPAA-compliant</strong> and does not sign a BAA. If your review requires a signed BAA, you need a vendor that will sign one. If your review starts with “can this workstation transcribe without uploading the recording,” local dictation is the control you actually have.</p>

<h2>What HIPAA-compliant transcription actually means</h2>

<p>A clinician dictating an HPI, a medication change, or a discharge plan is already in PHI territory. Compliance does not start when the note hits the chart. It starts at the microphone.</p>

<p>Treat the whole path:</p>

<ul>
  <li><strong>Capture:</strong> which device records, where audio is buffered, whether temp files remain on the endpoint</li>
  <li><strong>Processing:</strong> on the device, in your own environment, or at a vendor</li>
  <li><strong>Transfer and storage:</strong> who receives audio or text, for how long, and under what contract</li>
  <li><strong>Support and subprocessors:</strong> who can see customer content during normal operations</li>
</ul>

<p>A homepage that says “HIPAA compliant” is not enough. Ask which product surface the claim covers (app, API, admin console, support tools, backups, model training) and whether the vendor will sign a BAA for that surface. This is guidance on what to check, not a determination that any named vendor meets HIPAA.</p>

<h2>HIPAA-compliant dictation software vs speech to text vs medical transcription</h2>

<p>Buyers use these phrases for overlapping jobs:</p>

<table>
  <thead>
    <tr>
      <th>Search</th>
      <th>Usual job</th>
      <th>What to verify</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>HIPAA-compliant transcription</td>
      <td>Turn speech or a recording into a clinical note</td>
      <td>BAA (if a vendor processes PHI), where audio is processed, retention, access logs</td>
    </tr>
    <tr>
      <td>HIPAA-compliant dictation software</td>
      <td>Speak into the EHR, letter, or inbox in front of you</td>
      <td>Same as above, plus whether the app is a clinical platform or a desktop typer</td>
    </tr>
    <tr>
      <td>HIPAA-compliant speech to text / AI transcription</td>
      <td>Automated speech recognition, often with an AI cleanup step</td>
      <td>Whether the recognizer <em>and</em> any cleanup model send PHI off-device; who trains on it</td>
    </tr>
    <tr>
      <td>HIPAA-compliant medical transcription</td>
      <td>Clinic or hospital documentation workflow</td>
      <td>Often a BAA’d vendor or in-house process, not a consumer dictation app</td>
    </tr>
  </tbody>
</table>

<p>For sample note language (not a compliance product), see <a href="/en/blog/medical-dictation-examples">medical dictation examples</a>. For a clinical-platform comparison, see <a href="/en/blog/medical-dragon-dictation-software">Dragon Medical One alternative</a>. Mac-only: <a href="/en/blog/medical-dictation-software-mac">best medical dictation software for Mac</a>.</p>

<h2>On-device / local transcription as a privacy approach</h2>

<p>Sending audio to a cloud speech API creates a business associate relationship when that audio is PHI. Keeping recognition on the workstation shrinks that third-party surface: there is no vendor cloud receiving the recording for the speech step. That can simplify a security review. It does <strong>not</strong> by itself make the workflow HIPAA-compliant. You still have the endpoint, the chart system, your policies, and any other service that later sees the text.</p>

<p>HyperWhisper has three transcription paths. They are documented in <a href="/docs/data-privacy">data privacy</a>:</p>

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

<h2>What to check before you call a tool HIPAA-compliant</h2>

<ol>
  <li><strong>Will they sign a BAA, and what does it cover?</strong> App, API, support console, analytics, backups, subprocessors. A marketing page is not a BAA.</li>
  <li><strong>Where is audio processed?</strong> On the device, in your VPC, or in the vendor’s cloud. If the product has local and cloud modes, document each mode separately.</li>
  <li><strong>What is retained?</strong> Raw audio, transcripts, prompts, logs, temporary objects. How long, and who can retrieve them.</li>
  <li><strong>Is customer content used to train models?</strong> Default on, default off, or enterprise-only zero retention. Read the provider’s current API terms, not a blog post.</li>
  <li><strong>Who can see PHI in support?</strong> Named accounts, approval path, or broad vendor access.</li>
  <li><strong>Where does the text go next?</strong> Pasting into an EHR, a letter, or a consumer note app is a second path. The dictation app does not make that destination compliant.</li>
</ol>

<p>HyperWhisper fails check 1 on purpose: it does not sign a BAA and is not sold as HIPAA-compliant. It can still be the tool you use for <em>on-device</em> dictation into software you already run, if that matches your own policy. It cannot be the vendor you point a hospital committee at for a covered transcription service.</p>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux if you want local speech to text with no account. Keep cloud modes off when audio must stay on the workstation. For clinic-note examples, see <a href="/en/blog/medical-dictation-examples">medical dictation examples</a>. For Dragon Medical One vs a local app, see <a href="/en/blog/medical-dragon-dictation-software">Dragon Medical One alternative</a>.</p>

<h2>FAQ</h2>

<h3>What is HIPAA-compliant transcription?</h3>
<p>Transcription of PHI where the full workflow — capture, processing, storage, access, and vendors — meets HIPAA requirements. If a third party processes that PHI, a BAA is the usual contract. A local speech engine that never uploads audio reduces vendor exposure; it does not, by itself, make the workflow compliant.</p>

<h3>What should I look for in HIPAA-compliant dictation software?</h3>
<p>A written BAA if a vendor handles PHI, a clear map of where audio goes (on-device vs cloud), retention and deletion, and whether AI cleanup also leaves the device. Consumer dictation apps, including HyperWhisper, are not a substitute for a clinical documentation platform that will sign a BAA.</p>

<h3>Is there HIPAA-compliant AI transcription or speech to text?</h3>
<p>Some enterprise vendors sell speech to text under a BAA. Confirm that in writing, including which models, regions, and subprocessors. “AI transcription” with a consumer API key is usually not that product. HyperWhisper Cloud and BYOK send audio to backing providers and are not offered as HIPAA-compliant.</p>

<h3>Is HyperWhisper HIPAA compliant?</h3>
<p>No. HyperWhisper does not sign a BAA and is not offered as HIPAA-compliant or as fit for regulated clinical record keeping. Medical Mode is vocabulary and formatting only. Local models keep audio on the device after you download them. That is not a HIPAA certification.</p>

<h3>Does on-device transcription replace a BAA?</h3>
<p>No. On-device recognition avoids sending that recording to a speech vendor. You still have to handle the endpoint, the record system, and any other party that later sees the note. If a cloud provider <em>does</em> process PHI for you, ask them for a BAA; do not assume a local-mode app covers that cloud path.</p>
`;

export const hipaaCompliantTranscription: BlogPost = {
  locale: "en",
  slug: "hipaa-compliant-transcription",
  frontMatter: {
    title: "HIPAA Compliant Transcription ({{YEAR}})",
    description:
      "HIPAA-compliant transcription, dictation software, and speech to text: what to check, local vs cloud, and BAAs. HyperWhisper is not HIPAA certified.",
    date: "2026-12-01T16:00:00.000Z",
    tags: ["HIPAA", "Medical", "Transcription"],
    slug: "hipaa-compliant-transcription",
  },
  content: "",
  html,
};

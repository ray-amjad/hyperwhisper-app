import type { BlogPost } from "@/src/content/blog";

// HyperWhisper facts: messages/en.json, src/content/docs/data-privacy.mdx,
// models.mdx, transcription-modes.mdx, hipaa-compliant-transcription.ts, and
// app/[locale]/legal/privacy-policy (Medical Mode is vocabulary/formatting
// only; no BAA; not HIPAA-compliant / not HIPAA certified).
// Dragon Medical One facts: Microsoft's DMO page
// (microsoft.com/en-us/health-solutions/clinical-workflow/dragon-medical-one)
// and Microsoft Marketplace (HITRUST CSF-certified cloud speech for clinical
// documentation; no voice-profile training; per-user listing; purchase
// requires contacting DragonMarketplace@microsoft.com), re-read 2026-12-09.
// This page does not invent DMO list prices, repeat vendor accuracy
// percentages, or claim HyperWhisper is a HIPAA product. Re-read those
// sources before editing a claim.
const html = `
<p><strong>Updated December 9, 2026.</strong> <strong>Dragon medical dictation</strong> is the product family clinicians mean by “Dragon dictation medical,” “Dragon dictation software medical,” and “Dragon dictation for doctors”: today that is <strong>Dragon Medical One</strong> (Nuance / Microsoft) — a cloud speech system for clinical documentation. It is a per-user subscription, not a one-time desktop license. This page explains what it is, what it does not do, and when a local desktop app such as <a href="/en/download">HyperWhisper</a> is a cheaper alternative. HyperWhisper is <strong>not HIPAA certified</strong>.</p>

<h2>What is Dragon medical dictation?</h2>

<p>Dragon Medical One facts below are from <a href="https://www.microsoft.com/en-us/health-solutions/clinical-workflow/dragon-medical-one" rel="nofollow noopener" target="_blank">Microsoft's Dragon Medical One page</a> and the <a href="https://marketplace.microsoft.com/en-us/product/nuance_gskaff.dragon_medical_one_per_user?tab=overview" rel="nofollow noopener" target="_blank">Microsoft Marketplace listing</a> (re-read December 9, 2026). Confirm current editions, OS support, and contracts with Microsoft.</p>

<p>Microsoft describes Dragon Medical One as a cloud clinical documentation companion. On those pages it:</p>

<ul>
  <li>turns speech into clinical notes with no voice-profile training, including accent detection and audio calibration;</li>
  <li>lets clinicians dictate at the cursor or in a dictation box, and navigate notes with voice commands;</li>
  <li>adds AutoText, custom voice skills, and EHR-oriented workflows (Microsoft names Epic Haiku/Canto/Rover, Oracle Cerner PowerChart Touch, and MEDITECH Expanse);</li>
  <li>pairs with PowerMic Mobile so a smartphone can act as a wireless microphone;</li>
  <li>runs as vendor-hosted cloud speech. The Marketplace listing calls it a HITRUST CSF-certified cloud speech solution. Confirm a BAA with Microsoft; this page does not certify that.</li>
</ul>

<p>It is not the same product as Dragon Professional (the Windows desktop license for general office dictation). It is not a consumer iPhone dictation app. Older “Dragon Medical” desktop SKUs are not what Microsoft is selling on the current DMO page.</p>

<h2>Pricing and limitations</h2>

<p><strong>Pricing:</strong> Dragon Medical One is a paid <strong>per-user subscription</strong>. Microsoft's product page does not publish a self-serve checkout price. The Marketplace listing is “Dragon Medical One per user” and says pre-purchase coordination with <code>DragonMarketplace@microsoft.com</code> is required — a quote, not a cart. Reseller terms and setup fees vary. This page does not invent a monthly rate. Ask Microsoft or a partner for the current contract.</p>

<p><strong>Limitations</strong> that matter for a small practice or a doctor shopping “Dragon dictation for doctors”:</p>

<ul>
  <li><strong>Cloud audio.</strong> Speech is processed on the vendor's cloud, not on the workstation. That is the architecture Microsoft sells. It is the opposite of an on-device model.</li>
  <li><strong>Enterprise motion.</strong> EHR voice skills, AutoText sharing, PowerMic Mobile, and HITRUST-oriented contracts are built for health systems. A one-clinician shop is buying a platform, not a shortcut.</li>
  <li><strong>Recurring license.</strong> There is no “buy once” DMO SKU on the current Microsoft page. If the seat lapses, the dictation does.</li>
  <li><strong>Not a Mac desktop product on that page.</strong> DMO is a cloud companion with browser/EHR support. Confirm Mac and mobile clients with Microsoft before you budget a Mac clinic.</li>
  <li><strong>Not a general dictation app.</strong> It does not replace a global hotkey that pastes into Slack, a code editor, or a personal notes app. That is a different category: see <a href="/en/blog/best-dictation-software">best dictation software</a>.</li>
</ul>

<h2>Dragon Medical One vs HyperWhisper</h2>

<table>
  <thead>
    <tr>
      <th></th>
      <th>Dragon Medical One</th>
      <th>HyperWhisper (local)</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>What it is</td>
      <td>Cloud clinical documentation companion (Nuance / Microsoft)</td>
      <td>Desktop dictation app that pastes into the app in front</td>
    </tr>
    <tr>
      <td>Where audio goes</td>
      <td>Vendor-hosted cloud speech</td>
      <td>Stays on the device after you download a model</td>
    </tr>
    <tr>
      <td>Setup</td>
      <td>Microsoft describes no voice-profile training; purchase goes through Microsoft / a partner</td>
      <td>Download the app, download a model, press a shortcut</td>
    </tr>
    <tr>
      <td>HIPAA / BAA</td>
      <td>Enterprise clinical product; Marketplace lists HITRUST CSF certification. Confirm a BAA with Microsoft</td>
      <td>Not HIPAA certified. HyperWhisper does not sign a BAA</td>
    </tr>
    <tr>
      <td>EHR workflow</td>
      <td>Built around EHR documentation, AutoText, and voice skills</td>
      <td>Types into any text field; not an EHR platform</td>
    </tr>
    <tr>
      <td>Cost</td>
      <td>Paid per-user subscription; confirm with Microsoft. No self-serve list price on the product page</td>
      <td>App and local transcription free; optional pay-as-you-go cloud credits</td>
    </tr>
    <tr>
      <td>Best for</td>
      <td>Health systems that want a managed clinical documentation platform</td>
      <td>Small practices and clinicians who want private dictation into existing apps</td>
    </tr>
  </tbody>
</table>

<h2>Alternatives, including HyperWhisper</h2>

<p>Stay with Dragon Medical One when the job is standardized clinical documentation inside an EHR, with vendor-managed updates, AutoText, PowerMic Mobile, and a BAA you can actually get. That is what Microsoft sells.</p>

<p>If the need is “speak into the note, the inbox, and the letter without sending audio to a vendor,” a local desktop dictation app is the cheaper alternative. <a href="/en/download">HyperWhisper</a> fills that gap: the app and local transcription are free, and local transcription keeps audio on the device. It is not a replacement for Dragon Medical One's EHR command language, AutoText sharing, or PowerMic Mobile workflow, and it is <strong>not HIPAA certified</strong>.</p>

<p>Other paths, none of which this page ranks with star scores:</p>

<ul>
  <li><strong>Dragon Professional</strong> — general Windows desktop dictation (not the medical cloud product). Details: <a href="/en/blog/best-dictation-software-for-windows">best dictation software for Windows</a>.</li>
  <li><strong>On-device desktop dictation</strong> — HyperWhisper, or another local app, into the tools you already use.</li>
  <li><strong>Another BAA’d clinical vendor</strong> — if compliance review requires a signed BAA, pick a vendor that will sign one. HyperWhisper will not.</li>
</ul>

<h2>HIPAA: only what is true</h2>

<p>HyperWhisper, including HyperWhisper Cloud and Medical Mode, is <strong>not HIPAA certified</strong>, is <strong>not offered as HIPAA-compliant</strong>, and is not offered as fit for regulated clinical record keeping. We are not a healthcare provider and we do not sign a Business Associate Agreement (BAA). The same wording is on the <a href="/en/blog/hipaa-compliant-transcription">HIPAA-compliant transcription</a> page.</p>

<p>Medical Mode is a vocabulary and formatting feature only. It does not make the app a clinical documentation system. Optional cloud medical-tuned engines (for example Deepgram, AssemblyAI, or ElevenLabs medical models with your own key) send audio to that provider under that provider's terms. Read the <a href="/en/legal/privacy-policy">privacy policy</a> and <a href="/docs/data-privacy">data privacy docs</a> before you dictate about a patient.</p>

<p>If your compliance review requires a BAA and a HITRUST-certified clinical platform, that is Dragon Medical One's category. Confirm it with Microsoft. If your review starts with “can we keep audio on this workstation,” local transcription is the control you actually have. Local audio is not a HIPAA attestation.</p>

<h2>How HyperWhisper handles medical dictation</h2>

<p>Press a shortcut, speak, and the text is pasted where the cursor is — browser EHR fields, letters, secure chat, or a notes app. Custom vocabulary helps with drug names and clinic jargon. A medical mode can reformat what you said; it does not transcribe a room conversation as an ambient scribe.</p>

<p>The <a href="/docs/models">model library</a> includes Whisper (99+ languages), NVIDIA Parakeet, and other on-device engines. Cloud models are generally more accurate than local ones, and they leave the device.</p>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux. Keep cloud modes off when audio must stay on the workstation.</p>

<p>Mac-only comparison: <a href="/en/blog/medical-dictation-software-mac">best medical dictation software for Mac</a>. What to check for a BAA, local vs cloud, and HIPAA-compliant transcription as a buyer category: <a href="/en/blog/hipaa-compliant-transcription">HIPAA-compliant transcription</a>. Desktop dictation in general: <a href="/en/blog/best-dictation-software">best dictation software (2026)</a>. Voice-recognition category: <a href="/en/blog/best-voice-recognition-software">best voice recognition software</a>.</p>

<h2>FAQ</h2>

<h3>What is Dragon medical dictation?</h3>
<p><strong>Dragon medical dictation</strong> is Microsoft/Nuance Dragon Medical One: cloud speech for clinical documentation, sold as a per-user subscription, with EHR voice skills, AutoText, and optional PowerMic Mobile. It is not Dragon Professional, and it is not a free consumer app.</p>

<h3>Is there Dragon dictation software for doctors?</h3>
<p>Yes — Dragon Medical One is the current clinical product Microsoft sells for that job. Doctors in a health system that already has DMO should stay on it. Doctors who want private dictation into existing apps, without a clinical-platform seat, can use local <a href="/en/download">HyperWhisper</a> instead, knowing it is not HIPAA certified.</p>

<h3>How much does Dragon Medical One cost?</h3>
<p>It is a paid per-user subscription. Microsoft's product page has no self-serve price. Marketplace purchase requires contacting Microsoft. Confirm the current quote; this page does not invent a monthly rate.</p>

<h3>What is a good alternative to Dragon Medical One?</h3>
<p>If you need a managed, cloud clinical documentation platform with EHR voice skills, stay with Dragon Medical One and confirm the current contract with Microsoft. If you need private, cheaper dictation into apps you already use, <a href="/en/download">HyperWhisper</a> is the local desktop option: free unlimited on-device transcription, no account, audio stays on the device in local mode. It is not HIPAA certified.</p>

<h3>Is Dragon Medical good for small practices?</h3>
<p>It can be, when the practice is buying an EHR-centered documentation platform and will pay a per-user subscription. Many small practices are really buying “type by voice without another seat license.” That is a different product. HyperWhisper is the second kind.</p>

<h3>Is HyperWhisper HIPAA certified?</h3>
<p>No. HyperWhisper is not HIPAA certified, does not sign a BAA, and is not offered as HIPAA-compliant. Local transcription keeps audio on the device. That is not the same as a HIPAA attestation.</p>

<h3>Does local transcription keep patient audio on the computer?</h3>
<p>Yes, for HyperWhisper's on-device models, after you download the model. Cloud transcription does not. Turn cloud and post-processing off when the audio must not leave the machine.</p>
`;

export const medicalDragonDictationSoftware: BlogPost = {
  locale: "en",
  slug: "medical-dragon-dictation-software",
  frontMatter: {
    title: "Dragon Medical Dictation Software (2026)",
    description:
      "Dragon medical dictation: what it is, pricing limits, and alternatives. HyperWhisper is not HIPAA certified.",
    date: "2026-12-09T16:00:00.000Z",
    tags: ["Medical", "Dragon", "HIPAA"],
    slug: "medical-dragon-dictation-software",
  },
  content: "",
  html,
};

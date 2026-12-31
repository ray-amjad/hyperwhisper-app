import type { BlogPost } from "@/src/content/blog";

// HyperWhisper facts: messages/en.json, src/content/docs/data-privacy.mdx,
// models.mdx, transcription-modes.mdx, hipaa-compliant-transcription.ts, and
// app/[locale]/legal/privacy-policy (Medical Mode is vocabulary/formatting
// only; no BAA; not HIPAA-compliant / not HIPAA certified). No GDPR
// certification is claimed in those sources — do not invent one.
// Dragon Medical One facts: Microsoft's DMO page
// (microsoft.com/en-us/health-solutions/clinical-workflow/dragon-medical-one)
// and Microsoft Marketplace (HITRUST CSF-certified cloud speech for clinical
// documentation; no voice-profile training; accent detection; per-user listing;
// purchase requires contacting DragonMarketplace@microsoft.com), re-read
// 2026-12-15. Marketplace also publishes vendor accuracy percentages (e.g. 99%);
// this page does not repeat them. Dragon Copilot privacy/security white papers
// (learn.microsoft.com/en-us/industry/healthcare/dragon-copilot/whitepapers/*)
// document GDPR/HIPAA commitments for Copilot, a related SKU that includes
// DMO voice dictation plus DAX ambient listening — do not treat those papers
// as a DMO self-serve attestation. This page does not invent DMO list prices
// or claim HyperWhisper is a HIPAA or GDPR product. Re-read those sources
// before editing a claim.
const html = `
<p><strong>Updated December 15, 2026.</strong> Searchers comparing <strong>Dragon Medical One vs alternatives</strong> — “Dragon dictation medical,” “Dragon dictation software medical,” “Dragon dictation for doctors,” “Dragon Medical One vs Deepgram,” or replacing Dragon in a European hospital — are usually buying a <strong>clinical documentation platform</strong>, not a consumer dictation app. Today that product is <strong>Dragon Medical One</strong> (Nuance / Microsoft): vendor-hosted cloud speech for EHR notes, sold as a per-user subscription. This page is an honest comparison of accuracy (no invented percentages), privacy and on-device processing, HIPAA/GDPR considerations, and price. <a href="/en/download">HyperWhisper</a> is a local desktop alternative for private dictation into apps you already use. It is <strong>not HIPAA certified</strong> and is not offered as GDPR-certified clinical software.</p>

<h2>Dragon Medical One vs alternatives at a glance</h2>

<table>
  <thead>
    <tr>
      <th></th>
      <th>Dragon Medical One</th>
      <th>HyperWhisper (local)</th>
      <th>Deepgram (STT API)</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>What it is</td>
      <td>Cloud clinical documentation companion (Nuance / Microsoft)</td>
      <td>Desktop dictation app that pastes into the app in front</td>
      <td>Speech-to-text API, including medical-tuned models</td>
    </tr>
    <tr>
      <td>Where audio goes</td>
      <td>Vendor-hosted cloud speech</td>
      <td>Stays on the device after you download a model</td>
      <td>Provider cloud (HyperWhisper Cloud or your own key)</td>
    </tr>
    <tr>
      <td>Accuracy (what vendors actually document)</td>
      <td>Microsoft: no voice-profile training; automatic accent detection and audio calibration. Marketplace publishes a % figure; this page does not repeat it</td>
      <td>No published HyperWhisper WER. Custom vocabulary; Medical Mode is formatting only. Cloud engines are generally more accurate than local ones and leave the device</td>
      <td>API accuracy varies by model and audio. Not an EHR command platform. This page publishes no Deepgram vs Dragon score</td>
    </tr>
    <tr>
      <td>HIPAA / BAA</td>
      <td>Enterprise clinical product; Marketplace lists HITRUST CSF certification. Confirm a BAA with Microsoft</td>
      <td>Not HIPAA certified. HyperWhisper does not sign a BAA</td>
      <td>Confirm Deepgram’s own BAA and which model it covers. Routing audio through HyperWhisper is still not a HyperWhisper HIPAA product</td>
    </tr>
    <tr>
      <td>GDPR / EU hospital</td>
      <td>Cloud architecture. Confirm data residency, DPA, and GDPR processing with Microsoft for DMO. Copilot white papers are a different SKU</td>
      <td>Local transcription keeps audio on the workstation. Not offered as GDPR-certified clinical software</td>
      <td>Confirm Deepgram’s DPA and region. Not an on-premise hospital platform</td>
    </tr>
    <tr>
      <td>EHR workflow</td>
      <td>AutoText, voice skills, PowerMic Mobile; Microsoft names Epic Haiku/Canto/Rover, Oracle Cerner PowerChart Touch, MEDITECH Expanse</td>
      <td>Types into any text field; not an EHR platform</td>
      <td>Returns text (and optional extras on Deepgram’s own API). Not DMO’s command language</td>
    </tr>
    <tr>
      <td>Cost</td>
      <td>Paid per-user subscription; no self-serve list price. Contact DragonMarketplace@microsoft.com</td>
      <td>App and local transcription free; optional pay-as-you-go cloud credits</td>
      <td>Usage-based API pricing on Deepgram’s site; HyperWhisper Cloud is credits at the provider rate plus checkout fee</td>
    </tr>
    <tr>
      <td>Best for</td>
      <td>Health systems that want a managed clinical documentation platform</td>
      <td>Clinicians who want private, cheaper dictation into existing apps, knowing it is not a compliance product</td>
      <td>Builders wiring speech-to-text, not a DMO seat replacement</td>
    </tr>
  </tbody>
</table>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux. Keep cloud modes off when audio must stay on the workstation.</p>

<h2>What is Dragon medical dictation?</h2>

<p>Dragon Medical One facts below are from <a href="https://www.microsoft.com/en-us/health-solutions/clinical-workflow/dragon-medical-one" rel="nofollow noopener" target="_blank">Microsoft's Dragon Medical One page</a> and the <a href="https://marketplace.microsoft.com/en-us/product/nuance_gskaff.dragon_medical_one_per_user?tab=overview" rel="nofollow noopener" target="_blank">Microsoft Marketplace listing</a> (re-read December 15, 2026). Confirm current editions, OS support, and contracts with Microsoft.</p>

<p>Microsoft describes Dragon Medical One as a cloud clinical documentation companion. On those pages it:</p>

<ul>
  <li>turns speech into clinical notes with no voice-profile training, including accent detection and audio calibration;</li>
  <li>lets clinicians dictate at the cursor or in a dictation box, and navigate notes with voice commands;</li>
  <li>adds AutoText, custom voice skills, and EHR-oriented workflows (Microsoft names Epic Haiku/Canto/Rover, Oracle Cerner PowerChart Touch, and MEDITECH Expanse);</li>
  <li>pairs with PowerMic Mobile so a smartphone can act as a wireless microphone;</li>
  <li>runs as vendor-hosted cloud speech. The Marketplace listing calls it a HITRUST CSF-certified cloud speech solution. Confirm a BAA with Microsoft; this page does not certify that.</li>
</ul>

<p>It is not the same product as Dragon Professional (the Windows desktop license for general office dictation). It is not a consumer iPhone dictation app. Older “Dragon Medical” desktop SKUs are not what Microsoft is selling on the current DMO page.</p>

<h2>Accuracy: what is documented, what is not</h2>

<p>Microsoft’s DMO page talks about “greater accuracy,” “best-in-class speech recognition,” no voice-profile training, automatic accent detection, and audio calibration. The Marketplace listing also publishes a percentage. <strong>This page does not repeat vendor accuracy percentages</strong> — they are marketing figures on a specific (unpublished here) test, not a WER you can compare with Deepgram, Whisper, or HyperWhisper.</p>

<p>What you can compare without inventing a score:</p>

<ul>
  <li><strong>Domain.</strong> DMO is sold as clinical documentation speech, with AutoText and EHR voice skills. A general dictation app is not that product, even if its English WER looks good on a blog benchmark.</li>
  <li><strong>Adaptation.</strong> Microsoft documents no voice-profile training for DMO. HyperWhisper uses <a href="/docs/vocabulary">custom vocabulary</a> for drug names and clinic jargon. Medical Mode reformats what you said; it does not transcribe a room as an ambient scribe.</li>
  <li><strong>Local vs cloud.</strong> HyperWhisper’s docs state that cloud models are generally more accurate than local ones, and that they leave the device. Local Whisper / Parakeet / other on-device engines stay on the workstation after you download them. HyperWhisper does not publish a product WER. Score any candidate on your own notes; see <a href="/en/blog/speech-to-text-accuracy">speech-to-text accuracy</a>.</li>
</ul>

<p><strong>Dragon Medical One vs Deepgram:</strong> Deepgram is a speech-to-text API. DMO is an EHR-centered clinical documentation platform. They are not substitutes. HyperWhisper can send audio to Deepgram via HyperWhisper Cloud or a bring-your-own key; that is still not DMO, and it is still not a HIPAA-certified HyperWhisper workflow. This page does not rank them from reviews.</p>

<h2>Privacy and on-device processing</h2>

<p>Dragon Medical One’s documented architecture is <strong>cloud speech</strong>. Audio is processed on the vendor’s hosts, not as an on-device model you download to a clinic PC. That is what Microsoft sells: a managed companion with browser/EHR support and PowerMic Mobile.</p>

<p>HyperWhisper’s local path is the opposite control: after you download a model, recognition runs on the Mac, Windows, or Linux machine and the audio stays there. That is a location-of-audio fact from the <a href="/docs/data-privacy">data privacy docs</a>, not a hospital accreditation. Optional HyperWhisper Cloud and BYOK engines send audio to a backing provider. Turn those off when the review is “can this workstation transcribe without uploading the recording.”</p>

<p>On-device processing is why some European hospitals look at local dictation when replacing Dragon. It is not, by itself, GDPR compliance, HIPAA compliance, or an EHR rollout.</p>

<h2>HIPAA and GDPR: only what is true</h2>

<p><strong>Dragon Medical One.</strong> The Marketplace listing calls DMO a HITRUST CSF-certified cloud speech solution. Confirm a Business Associate Agreement with Microsoft for the SKU you actually buy. This page does not certify HIPAA compliance for DMO.</p>

<p><strong>GDPR / European hospital.</strong> Microsoft’s public DMO marketing pages do not publish a self-serve GDPR attestation or a data-residency picker. Confirm processing location, a DPA, and GDPR terms with Microsoft for an EU/UK deployment. Microsoft does publish GDPR and HIPAA privacy documentation for <strong>Dragon Copilot</strong> — a related clinical product that Microsoft describes as bringing together DMO’s voice dictation and DAX Copilot’s ambient listening. That is a different SKU. Do not assume Copilot’s white papers are your DMO contract. Sources: <a href="https://learn.microsoft.com/en-us/industry/healthcare/dragon-copilot/whitepapers/privacy" rel="nofollow noopener" target="_blank">Dragon Copilot privacy white paper</a> and <a href="https://learn.microsoft.com/en-us/industry/healthcare/dragon-copilot/whitepapers/security" rel="nofollow noopener" target="_blank">security white paper</a> (re-read December 15, 2026).</p>

<p><strong>HyperWhisper.</strong> HyperWhisper, including HyperWhisper Cloud and Medical Mode, is <strong>not HIPAA certified</strong>, is <strong>not offered as HIPAA-compliant</strong>, and is not offered as fit for regulated clinical record keeping. We are not a healthcare provider and we do not sign a BAA. The same wording is on the <a href="/en/blog/hipaa-compliant-transcription">HIPAA-compliant transcription</a> page and the <a href="/en/legal/privacy-policy">privacy policy</a>. HyperWhisper also does <strong>not</strong> publish a GDPR certification or a clinical DPA. Local transcription keeps audio on the device. That is not a GDPR or HIPAA attestation. If your compliance review requires a signed BAA and a HITRUST-certified clinical platform, that is Dragon Medical One’s category — confirm it with Microsoft.</p>

<h2>Pricing and limitations</h2>

<p><strong>Pricing:</strong> Dragon Medical One is a paid <strong>per-user subscription</strong>. Microsoft's product page does not publish a self-serve checkout price. The Marketplace listing is “Dragon Medical One per user” and says pre-purchase coordination with <code>DragonMarketplace@microsoft.com</code> is required — a quote, not a cart. Reseller terms and setup fees vary. This page does not invent a monthly rate. Ask Microsoft or a partner for the current contract.</p>

<p>HyperWhisper’s app and local transcription are free. Optional HyperWhisper Cloud is pay-as-you-go credits; there is no dictation subscription. Confirm current credit packs on the site before you budget.</p>

<p><strong>Limitations</strong> that matter for a small practice or a doctor shopping “Dragon dictation for doctors”:</p>

<ul>
  <li><strong>Cloud audio.</strong> Speech is processed on the vendor's cloud, not on the workstation. That is the architecture Microsoft sells. It is the opposite of an on-device model.</li>
  <li><strong>Enterprise motion.</strong> EHR voice skills, AutoText sharing, PowerMic Mobile, and HITRUST-oriented contracts are built for health systems. A one-clinician shop is buying a platform, not a shortcut.</li>
  <li><strong>Recurring license.</strong> There is no “buy once” DMO SKU on the current Microsoft page. If the seat lapses, the dictation does.</li>
  <li><strong>Not a Mac desktop product on that page.</strong> DMO is a cloud companion with browser/EHR support. Confirm Mac and mobile clients with Microsoft before you budget a Mac clinic.</li>
  <li><strong>Not a general dictation app.</strong> It does not replace a global hotkey that pastes into Slack, a code editor, or a personal notes app. That is a different category: see <a href="/en/blog/best-dictation-software">best dictation software</a>.</li>
</ul>

<h2>When to stay on Dragon, when a local app is the alternative</h2>

<p>Stay with Dragon Medical One when the job is standardized clinical documentation inside an EHR, with vendor-managed updates, AutoText, PowerMic Mobile, and a BAA you can actually get. That is what Microsoft sells.</p>

<p>If the need is “speak into the note, the inbox, and the letter without sending audio to a vendor,” a local desktop dictation app is the cheaper alternative. <a href="/en/download">HyperWhisper</a> fills that gap: the app and local transcription are free, and local transcription keeps audio on the device. It is not a replacement for Dragon Medical One's EHR command language, AutoText sharing, or PowerMic Mobile workflow, and it is <strong>not HIPAA certified</strong>.</p>

<p>Other paths, none of which this page ranks with star scores:</p>

<ul>
  <li><strong>Dragon Professional</strong> — general Windows desktop dictation (not the medical cloud product). Details: <a href="/en/blog/best-dictation-software-for-windows">best dictation software for Windows</a>.</li>
  <li><strong>On-device desktop dictation</strong> — HyperWhisper, or another local app, into the tools you already use.</li>
  <li><strong>Another BAA’d clinical vendor</strong> — if compliance review requires a signed BAA, pick a vendor that will sign one. HyperWhisper will not.</li>
  <li><strong>A speech API such as Deepgram</strong> — for product engineering, not as a drop-in DMO EHR platform.</li>
</ul>

<h2>How HyperWhisper handles medical dictation</h2>

<p>Press a shortcut, speak, and the text is pasted where the cursor is — browser EHR fields, letters, secure chat, or a notes app. Custom vocabulary helps with drug names and clinic jargon. A medical mode can reformat what you said; it does not transcribe a room conversation as an ambient scribe.</p>

<p>The <a href="/docs/models">model library</a> includes Whisper (99+ languages), NVIDIA Parakeet, and other on-device engines. Cloud models are generally more accurate than local ones, and they leave the device.</p>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux. Keep cloud modes off when audio must stay on the workstation.</p>

<p>Mac-only comparison: <a href="/en/blog/medical-dictation-software-mac">best medical dictation software for Mac</a>. What to check for a BAA, local vs cloud, and HIPAA-compliant transcription as a buyer category: <a href="/en/blog/hipaa-compliant-transcription">HIPAA-compliant transcription</a>. Desktop dictation in general: <a href="/en/blog/best-dictation-software">best dictation software ({{YEAR}})</a>. Voice-recognition category: <a href="/en/blog/best-voice-recognition-software">best voice recognition software</a>.</p>

<h2>FAQ</h2>

<h3>What is Dragon medical dictation?</h3>
<p><strong>Dragon medical dictation</strong> is Microsoft/Nuance Dragon Medical One: cloud speech for clinical documentation, sold as a per-user subscription, with EHR voice skills, AutoText, and optional PowerMic Mobile. It is not Dragon Professional, and it is not a free consumer app.</p>

<h3>Is there Dragon dictation software for doctors?</h3>
<p>Yes — Dragon Medical One is the current clinical product Microsoft sells for that job. Doctors in a health system that already has DMO should stay on it. Doctors who want private dictation into existing apps, without a clinical-platform seat, can use local <a href="/en/download">HyperWhisper</a> instead, knowing it is not HIPAA certified.</p>

<h3>How does Dragon Medical One compare on accuracy?</h3>
<p>Microsoft documents no voice-profile training, accent detection, and audio calibration. The Marketplace listing also publishes a percentage; this page does not repeat vendor accuracy figures. HyperWhisper does not publish a WER. Compare any system on your own notes.</p>

<h3>Is Dragon Medical One HIPAA compliant? Is it safe for patient data?</h3>
<p>Microsoft sells DMO as a HITRUST CSF-certified cloud speech solution. Confirm a BAA with Microsoft for your contract. Cloud processing is the architecture. HyperWhisper is not HIPAA certified and does not sign a BAA; local mode keeps audio on the device, which is not a HIPAA attestation.</p>

<h3>Can a European hospital replace Dragon dictation with on-device software?</h3>
<p>DMO is vendor-hosted cloud speech. If the review requires processing on the hospital workstation, that is a different architecture. Local <a href="/en/download">HyperWhisper</a> keeps audio on the device after you download a model. It is not an EHR platform, not HIPAA certified, and not offered as GDPR-certified clinical software. Confirm DMO’s own DPA and residency with Microsoft if you stay on Dragon.</p>

<h3>Dragon Medical One vs Deepgram — which should I use?</h3>
<p>They solve different jobs. DMO is a clinical documentation platform with EHR voice skills. Deepgram is a speech-to-text API. HyperWhisper can call Deepgram; that still is not DMO, and HyperWhisper is not HIPAA certified. This page does not rank them from reviews.</p>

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
    title: "Dragon Medical One vs Alternatives ({{YEAR}})",
    description:
      "Dragon Medical One vs alternatives for medical dictation. Accuracy, on-device privacy, HIPAA/GDPR, price. HyperWhisper is not HIPAA certified.",
    date: "2026-12-15T16:00:00.000Z",
    tags: ["Medical", "Dragon", "HIPAA"],
    slug: "medical-dragon-dictation-software",
  },
  content: "",
  html,
};

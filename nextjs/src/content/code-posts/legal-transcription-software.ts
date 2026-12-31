import type { BlogPost } from "@/src/content/blog";

// HyperWhisper facts: messages/en.json, docs/data-privacy.mdx,
// docs/vocabulary.mdx, docs/file-transcription.mdx, docs/transcription-modes.mdx,
// docs/system-requirements.mdx, hipaa-compliant-transcription.ts. Local models
// keep audio on the device after download; Cloud/BYOK send audio to a provider.
// HyperWhisper does not sign a BAA and is not offered as HIPAA-compliant — do
// not treat attorney-client confidentiality as a certification.
// Dragon Legal v16: dragon.nuance.com/en-us/dragon-legal, re-read 2026-12-19
// (Windows 10/11; legal vocabulary trained on more than 400 million words from
// legal documents; citation formatting; custom word lists; live dictation and
// file transcription; no Mac edition; no list price on that page).
// Rev: rev.com homepage FAQ, re-read 2026-12-19 (cloud investigative / legal
// transcription platform; files uploaded; SOC 2 Type II; HIPAA/CJIS on higher
// plans per their FAQ). Otter: otter.ai (meeting notetaker, cloud). Trint:
// trint.com (cloud transcription editor; “Trint for Law Firms”; ISO 27001;
// they state they do not train algorithms on your transcripts). This page
// does not invent prices, BAAs, or vendor accuracy percentages.
const html = `
<p><strong>Updated December 19, 2026.</strong> <strong>Legal transcription software</strong> for lawyers and legal teams is two different jobs that vendors like to sell as one: <strong>desktop dictation</strong> into the brief, email, or practice-management field in front of you, and <strong>audio-file transcription</strong> of depositions, calls, and recordings. Client confidentiality starts at the microphone. If the recording must not sit in a vendor cloud, transcribe it on the workstation. <a href="/en/download">HyperWhisper</a> is local, offline dictation and file transcription on Mac, Windows, and Linux. It is not Dragon Legal, not a case workspace, and not a BAA product.</p>

<h2>Client confidentiality and local / offline transcription</h2>

<p>Attorney-client privilege and work-product protection are legal duties, not a checkbox on a speech app. This page is buyer guidance, not legal advice. A cloud transcriber that keeps your audio is a third party in the path. A local engine that never uploads the file shrinks that surface. Neither fact, by itself, makes the workflow compliant with a bar rule, a protective order, or HIPAA.</p>

<p>HyperWhisper has three paths, documented in <a href="/docs/data-privacy">data privacy</a>:</p>

<ul>
  <li><strong>Local models</strong> (Whisper, Parakeet, and the other on-device engines) — after you download the model, the recording stays on the computer. No speech vendor receives the audio for that job.</li>
  <li><strong>HyperWhisper Cloud</strong> — audio goes to a backing provider. HyperWhisper does not store the audio on its own servers; provider retention still applies. HyperWhisper does not sign a BAA.</li>
  <li><strong>Your own API key</strong> — the device sends audio to that provider under <em>their</em> terms.</li>
</ul>

<p>For privileged dictation and depositions you intend to keep in-house, use a local model and leave cloud transcription and cloud post-processing off. Optional AI cleanup sends the <em>transcript</em> to the language-model provider you chose. HyperWhisper is <strong>not offered as HIPAA-compliant</strong> and does not sign a BAA. If a review requires a signed BAA, pick a vendor that will sign one. More on that bar: <a href="/en/blog/hipaa-compliant-transcription">HIPAA-compliant transcription</a>.</p>

<h2>Legal terminology and custom vocabulary</h2>

<p>Legal English is a word list: style of cause, citations, captions, party names, Latin, local rules. A general consumer recognizer will write “ser-shee-or-are-eye.” A legal-specific engine (Dragon Legal’s built-in vocabulary) or a list you maintain is the actual control.</p>

<p>HyperWhisper does not ship a 400-million-word legal lexicon. You add terms in <a href="/docs/vocabulary">custom vocabulary</a> — case names, judges, statutes, client spellings — and they apply to the raw transcript and to any cleanup pass. Modes can use a custom prompt (“format as a letter to opposing counsel”) if you turn post-processing on; that pass is optional and, if it is a cloud LLM, it leaves the machine.</p>

<p>Dragon Legal, on Nuance’s page, is the product that advertises a specialized legal vocabulary, automatic legal-citation formatting, and shareable custom word lists and voice commands. That is the drafting-desk SKU. HyperWhisper is the private typer you point at Word, Clio, Outlook, or a CMS, plus local file import. It does not insert citation macros or run Nuance Management Center.</p>

<h2>Desktop dictation vs audio file transcription</h2>

<p>Buy the job you have:</p>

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
      <td>Dictate into the document in front of you</td>
      <td>A global shortcut, any text field, ideally on-device</td>
      <td>HyperWhisper (Mac/Windows/Linux); Dragon Legal (Windows)</td>
    </tr>
    <tr>
      <td>Turn a recording into a transcript</td>
      <td>File import, optional human review, optional case workspace</td>
      <td>HyperWhisper Transcribe File (local); Rev; Trint; Dragon file transcription</td>
    </tr>
    <tr>
      <td>Notes from a live meeting or call</td>
      <td>A meeting bot or a recorder in the call</td>
      <td>Otter (cloud meeting notes). Not desktop dictation.</td>
    </tr>
  </tbody>
</table>

<p>HyperWhisper does both of the first two on the desktop: push-to-talk dictation, and <a href="/docs/file-transcription">Transcribe File</a> for an audio or video file already on disk. It is not a meeting bot and it does not label speakers. How-to for files: <a href="/en/blog/how-to-transcribe-audio-to-text">how to transcribe audio to text</a>.</p>

<h2>HyperWhisper vs Dragon Legal vs Rev vs Otter vs Trint</h2>

<p>Facts below are from each vendor’s current product page (read 19 December 2026), plus HyperWhisper’s own docs. This table does not repeat vendor accuracy percentages or quote a Dragon list price — Nuance’s Dragon Legal page has none.</p>

<table>
  <thead>
    <tr>
      <th></th>
      <th>HyperWhisper (local)</th>
      <th>Dragon Legal v16</th>
      <th>Rev</th>
      <th>Otter</th>
      <th>Trint</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>What it is</td>
      <td>Desktop dictation app that pastes into the app in front; also file import</td>
      <td>Windows legal dictation and transcription (Nuance / Microsoft)</td>
      <td>Cloud investigative / legal transcription platform (case files, depositions)</td>
      <td>Cloud AI meeting notetaker</td>
      <td>Cloud transcription editor (media-first; also sold to law firms)</td>
    </tr>
    <tr>
      <td>Where audio goes</td>
      <td>Stays on the device after you download a model</td>
      <td>Installed Windows software for v16; Dragon Legal Anywhere is a separate cloud SKU</td>
      <td>Uploaded to Rev. They publish SOC 2 Type II; HIPAA/CJIS on higher plans per their FAQ</td>
      <td>Uploaded to Otter (meetings, imports)</td>
      <td>Uploaded to Trint. They state they do not train algorithms on your transcripts; ISO 27001; EU or US storage options</td>
    </tr>
    <tr>
      <td>Legal terminology</td>
      <td>Custom vocabulary you add; no bundled legal lexicon or citation formatter</td>
      <td>Nuance: vocabulary trained on more than 400 million words from legal documents; citation formatting; shareable custom words and commands</td>
      <td>Legal transcription as a service, including human-verified orders — not a desktop vocabulary</td>
      <td>General meeting vocabulary</td>
      <td>General transcription; you correct in their editor</td>
    </tr>
    <tr>
      <td>Mac / Windows / Linux</td>
      <td>macOS 14.6+, Windows 10/11, Ubuntu/Debian</td>
      <td>Windows 10 and 11. No Mac edition on Nuance’s page</td>
      <td>Web (and their mobile app)</td>
      <td>Web; they also advertise a desktop recorder for meetings</td>
      <td>Web</td>
    </tr>
    <tr>
      <td>Dictation into Word / Clio / email</td>
      <td>Yes — global hotkey in any text field</td>
      <td>Yes, on Windows, with Dragon commands and macros</td>
      <td>No — upload or capture into Rev’s workspace</td>
      <td>No — meeting notes, not a system-wide typer</td>
      <td>No — transcript lives in Trint</td>
    </tr>
    <tr>
      <td>Audio file transcription</td>
      <td>Transcribe File, local, no file-size limit on local models</td>
      <td>Yes (Nuance: front-end live and back-end from recordings)</td>
      <td>Core product</td>
      <td>Import on paid plans; still a meeting product</td>
      <td>Core product (live and uploaded)</td>
    </tr>
    <tr>
      <td>Cost</td>
      <td>App and local transcription free; optional pay-as-you-go cloud credits</td>
      <td>Paid Windows license. Nuance publishes no self-serve price — contact them or a reseller</td>
      <td>Subscription and per-minute AI/human transcription; check Rev</td>
      <td>Free and paid meeting plans; check Otter</td>
      <td>Paid cloud seats; check Trint</td>
    </tr>
    <tr>
      <td>Best for</td>
      <td>Private dictation and local transcripts when audio must stay on the workstation</td>
      <td>All-day Windows legal drafting with citation macros and a shared firm vocabulary</td>
      <td>Depositions, body-cam, and case files you are willing to upload for search and (optionally) human transcript</td>
      <td>Internal meeting notes, not privileged file work</td>
      <td>Searchable, editable transcripts of recordings you are willing to upload</td>
    </tr>
  </tbody>
</table>

<p>Sources: <a href="https://dragon.nuance.com/en-us/dragon-legal" rel="nofollow noopener" target="_blank">Nuance Dragon Legal</a>, <a href="https://www.rev.com/" rel="nofollow noopener" target="_blank">Rev</a>, <a href="https://otter.ai/" rel="nofollow noopener" target="_blank">Otter</a>, <a href="https://trint.com/" rel="nofollow noopener" target="_blank">Trint</a>.</p>

<p><strong>Dragon Legal</strong> is the incumbent for Windows firms that want a legal lexicon, citation formatting, and voice macros. There is no Mac SKU on that page. If you are on a Mac, you are not choosing “Dragon vs HyperWhisper on the same OS” — you are choosing a Windows VM plus Dragon, or a Mac-native app.</p>

<p><strong>Rev</strong> is a cloud case-and-transcript platform. Audio leaves the machine. That is the right shape for a deposition you will pay a human to certify, or a discovery corpus you want searchable in their workspace. It is the wrong shape if the file must not be uploaded.</p>

<p><strong>Otter</strong> is a meeting notetaker. Use it for internal stand-ups, not as “legal transcription software” for a client recording you cannot send to a SaaS.</p>

<p><strong>Trint</strong> is a cloud editor with playback-linked transcripts. Useful when the deliverable is a verified quote from a recording you are allowed to upload. Not a desktop dictation shortcut.</p>

<p><strong>HyperWhisper</strong> is the local option: dictate into the tools you already use, or drop a file on the computer, without a legal-specific command language. <a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux. Keep cloud modes off when the matter cannot leave the workstation.</p>

<h2>FAQ</h2>

<h3>What is the best legal transcription software for a law firm?</h3>
<p>Match the job. Privileged dictation and in-house files: an on-device app (HyperWhisper, or Dragon Legal on Windows). Certified deposition transcripts and searchable case media: a cloud legal transcription vendor (Rev, and similar) under a contract your committee accepts. Meeting notes: Otter is a meeting product, not a substitute for either.</p>

<h3>Can I transcribe depositions offline?</h3>
<p>Yes, if the file is on the computer and the engine is local. In HyperWhisper: Transcribe File with a local model. That is not a court reporter, not speaker-labelled, and not a certified transcript. For a transcript that has to hold up as a vendor work product, use a service that sells that.</p>

<h3>Does HyperWhisper replace Dragon Legal?</h3>
<p>Not as a citation-macro and firm-vocabulary platform. It replaces “I need to talk into Word or Clio on a Mac without uploading the audio,” which Dragon Legal v16 does not cover because it is Windows-only on Nuance’s page.</p>

<h3>Is Otter OK for client calls?</h3>
<p>Only if your policy allows a cloud meeting notetaker to receive that audio. Otter is not local dictation and is not a file-transcription desk for privileged recordings.</p>

<h3>Does HyperWhisper keep legal audio on the device?</h3>
<p>With a local model, yes, after the model is downloaded. Cloud and BYOK paths send audio to a provider. HyperWhisper does not sign a BAA. Confirm the current wording in the <a href="/en/legal/privacy-policy">privacy policy</a>.</p>
`;

export const legalTranscriptionSoftware: BlogPost = {
  locale: "en",
  slug: "legal-transcription-software",
  frontMatter: {
    title: "Legal Transcription Software for Lawyers ({{YEAR}})",
    description:
      "Legal transcription software for lawyers: confidential local/offline transcription, legal vocabulary, vs Dragon Legal, Rev, Otter, Trint.",
    date: "2026-12-19T14:00:00.000Z",
    tags: ["Legal", "Transcription", "Dictation", "Privacy"],
    slug: "legal-transcription-software",
  },
  content: "",
  html,
};

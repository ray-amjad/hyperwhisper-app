import type { BlogPost } from "@/src/content/blog";

// Sample notes below are fictional teaching templates, not real patient
// records and not a clinical documentation product. HyperWhisper HIPAA /
// BAA / Medical Mode: privacy policy and data-privacy.mdx. Local vs Cloud
// vs BYOK from data-privacy.mdx. Platforms: system-requirements.mdx.
// Spoken punctuation: HyperWhisper always matches “new line” / “new
// paragraph” (both → paragraph break, even with post-processing off:
// docs/voice-commands.mdx, hw-text process_voice_commands). Other cues
// are LLM judgments when post-processing is on. Apple mh40695 commands
// (caps on, numeral, Return once vs twice) are Apple Dictation only.
// HyperWhisper is not offered as HIPAA-compliant and does not sign a BAA.
// Do not invent accuracy numbers or a BAA.
const html = `
<p><strong>Updated December 23, 2026.</strong> These <strong>medical dictation examples</strong> are sample / fictional templates for SOAP notes, consultation letters, imaging summaries, and discharge summaries — the language people mean by <strong>medical dictation</strong>, <strong>medical transcription examples</strong>, and <strong>medical dictations</strong>. They are teaching copy, not real patients, and not a compliance product. After the templates: how to dictate them faster on Mac, Windows, and Linux with on-device models. <a href="/en/download">HyperWhisper</a> pastes into the note in front of you. It is <strong>not offered as HIPAA-compliant</strong> and does not sign a BAA.</p>

<p><a href="/en/download">Download HyperWhisper</a> — free local dictation on Mac, Windows, and Linux. Keep cloud modes off when the recording must stay on the workstation.</p>

<p><strong>Sample / fictional.</strong> Names, dates, findings, and meds below are made up for structure practice. Do not copy them into a chart as if they were a real encounter. Review every real note yourself.</p>

<h2>SOAP note (sample / fictional)</h2>

<p>Speak the heading, then the content. In HyperWhisper, say “new paragraph” between sections — that command inserts a paragraph break even when AI post-processing is off. Pausing and starting a new utterance also works.</p>

<blockquote>
<p><strong>Subjective.</strong> Alex Rivera is a 54-year-old who presents with three days of productive cough, low-grade fever, and right-sided pleuritic pain. No hemoptysis. No known COVID exposure. Former smoker, quit ten years ago. Allergies: penicillin — rash.</p>
<p><strong>Objective.</strong> Temperature 38.1, heart rate 92, oxygen saturation 96 percent on room air. Ill-appearing but not in distress. Lungs: crackles at the right base. Heart: regular. No edema.</p>
<p><strong>Assessment.</strong> Community-acquired pneumonia, right lower lobe, suspected. Differential includes viral bronchitis and pulmonary embolism; Wells score is low. No penicillin.</p>
<p><strong>Plan.</strong> Chest x-ray today. Start doxycycline. Safety-net: return for worsening shortness of breath, chest pain, or oxygen saturation below 94 percent. Follow up in 48 hours. Counseled on smoking relapse risk.</p>
</blockquote>

<p>What to say out loud (same fictional note): “Subjective new paragraph Alex Rivera is a 54-year-old who presents with three days of productive cough …” You do need the headings. Commas and periods are not deterministic HyperWhisper commands; with post-processing off, add them yourself if the model did not.</p>

<h2>Consultation letter (sample / fictional)</h2>

<blockquote>
<p>Dear Dr. Jordan Hale,</p>
<p>Thank you for referring Sam Ortiz for evaluation of progressive exertional dyspnea. I saw Sam in clinic on 12 March 2026.</p>
<p>History is as you described. Exam today showed a clear chest and no ankle edema. NT-proBNP is pending. I have arranged an echocardiogram and will write again when the result is back.</p>
<p>In the meantime I have asked Sam to weigh daily and to call for a two-pound gain in a day or five pounds in a week.</p>
<p>With kind regards,</p>
<p>Dr. Priya Shah</p>
</blockquote>

<p>A letter is spoken sentences plus “new paragraph” between blocks. If you use HyperWhisper’s Mail mode with post-processing on, the app can add a greeting and sign-off — that pass sends the transcript to the language-model provider unless you use local post-processing. For a private letter, leave post-processing off and speak the frame yourself.</p>

<h2>Imaging / radiology summary (sample / fictional)</h2>

<blockquote>
<p><strong>Indication.</strong> Cough and fever. Evaluate for pneumonia.</p>
<p><strong>Technique.</strong> PA and lateral chest radiograph.</p>
<p><strong>Findings.</strong> There is a patchy opacity in the right lower lobe. The left lung is clear. No pneumothorax. Heart size is normal. No pleural effusion.</p>
<p><strong>Impression.</strong> Right lower-lobe opacity, consistent with pneumonia in the appropriate clinical setting.</p>
</blockquote>

<p>Radiology dictation is heading-heavy. Say the heading, then “new paragraph,” then the content. Spell out laterality every time (right, left). If a recognizer writes “write lower lobe,” fix it before the report leaves you — laterality errors are the ones that matter.</p>

<h2>Discharge summary (sample / fictional)</h2>

<blockquote>
<p><strong>Admission diagnosis.</strong> Community-acquired pneumonia, right lower lobe.</p>
<p><strong>Hospital course.</strong> Admitted from clinic on 12 March 2026. Treated with doxycycline. Oxygen weaned to room air on day two. Repeat chest film improved. Blood cultures no growth.</p>
<p><strong>Discharge medications.</strong> Doxycycline 100 milligrams twice daily to complete a five-day course. Continue home lisinopril 10 milligrams daily. No penicillin.</p>
<p><strong>Follow-up.</strong> Primary care in one week, or sooner for fever, chest pain, or shortness of breath. Chest x-ray in six weeks if not a never-smoker with a clear film.</p>
<p><strong>Condition on discharge.</strong> Stable, on room air.</p>
</blockquote>

<h2>Spoken punctuation and formatting tips</h2>

<p>What you can say depends on which listener is filling the note. Do not treat Apple Dictation’s command list as HyperWhisper’s.</p>

<h3>HyperWhisper with post-processing off</h3>

<p>The only spoken commands HyperWhisper always applies are <strong>new line</strong> and <strong>new paragraph</strong>. Both insert a paragraph break (a blank line). They work on Mac, Windows, and Linux even when AI post-processing is off — documented in <a href="/docs/voice-commands">voice commands</a>. Cues such as “period,” “caps on,” or “numeral” are <em>not</em> deterministic HyperWhisper commands; with post-processing off they can appear as those words in the note.</p>

<h3>HyperWhisper with post-processing on</h3>

<p>The Hyper preset’s language-model pass can also turn spoken punctuation and corrections into marks. From the same docs:</p>

<table>
  <thead>
    <tr>
      <th>Say</th>
      <th>Result</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>new line / new paragraph</td>
      <td>A paragraph break (exact match, also works with post-processing off)</td>
    </tr>
    <tr>
      <td>exclamation mark / question mark</td>
      <td>! or ? (LLM judgment)</td>
    </tr>
    <tr>
      <td>…at example dot com</td>
      <td>An email or URL (LLM judgment)</td>
    </tr>
    <tr>
      <td>…in capitals</td>
      <td>The requested phrase in uppercase (LLM judgment)</td>
    </tr>
    <tr>
      <td>Actually I mean… / Sorry I mean…</td>
      <td>Keeps the correction (LLM judgment)</td>
    </tr>
    <tr>
      <td>First… second… third…</td>
      <td>A numbered list (LLM judgment)</td>
    </tr>
  </tbody>
</table>

<p>That pass sends the transcript to the language-model provider unless you use local Gemma on Apple Silicon. For a private clinical note, leave post-processing off and type leftover punctuation yourself.</p>

<h3>Apple Dictation (Mac only)</h3>

<p>If you are using built-in Apple Dictation instead of HyperWhisper, Apple’s <a href="https://support.apple.com/guide/mac-help/commands-for-dictating-text-mh40695/mac" rel="nofollow noopener" target="_blank">commands for dictating text</a> include period, comma, colon, new line (Return once), new paragraph (Return twice), caps on / caps off, and numeral. Those commands are Apple’s. HyperWhisper does not implement “caps on” or “numeral” as exact matches.</p>

<p>Clinic-specific habits that help any engine:</p>

<ul>
  <li>Say laterality in full: “right,” “left,” “bilateral.” Do not rely on a later correction.</li>
  <li>Say doses as “100 milligrams twice daily,” not “one hundred milligrams BID,” unless your vocabulary list includes BID.</li>
  <li>Add drug names, clinic phrases, and clinician surnames to <a href="/docs/vocabulary">custom vocabulary</a>. A general recognizer will guess “doxy cycling.”</li>
  <li>Speak the heading before the paragraph. The template is the structure; the engine will not invent SOAP for you.</li>
</ul>

<h2>Dictate these faster on Mac, Windows, and Linux</h2>

<p>Put the cursor in the EHR field, letter, or notes app. Start a listener. Speak one section at a time. Built-in Apple Dictation and Windows <kbd>Win</kbd>+<kbd>H</kbd> already cover a short phrase. They are a weak fit for a full SOAP: Apple stops after 30 seconds of silence, Win+H uses online speech, and neither learns your drug list.</p>

<p><a href="/en/download">HyperWhisper</a> is the dedicated desktop option: a global hotkey (default <kbd>⌥</kbd>+<kbd>Space</kbd> on Mac; <kbd>Ctrl</kbd>+<kbd>Alt</kbd> on Windows and Linux) that pastes into any text field. After you download a local Whisper or Parakeet model, audio stays on the device. Unlimited local transcription, no account. macOS 14.6+, Windows 10/11, Ubuntu 22.04+ or Debian 12+ (amd64).</p>

<p>HyperWhisper has three paths, documented in <a href="/docs/data-privacy">data privacy</a>:</p>

<ul>
  <li><strong>Local models</strong> — after you download the model, the recording stays on the computer. No speech vendor receives the audio for that job.</li>
  <li><strong>HyperWhisper Cloud</strong> — audio goes to a backing provider. HyperWhisper does not store the audio on its own servers; provider retention still applies. HyperWhisper does not sign a BAA.</li>
  <li><strong>Your own API key</strong> — the device sends audio to that provider under <em>their</em> terms.</li>
</ul>

<p>Use a local model, and leave cloud transcription and cloud post-processing off, when the recording must not leave the machine. Medical Mode only changes vocabulary and formatting. It does not create a BAA or a clinical documentation platform. HyperWhisper, including HyperWhisper Cloud and Medical Mode, is <strong>not offered as HIPAA-compliant</strong> and does not sign a BAA. If a review requires a signed BAA, pick a vendor that will sign one. Details: <a href="/en/blog/hipaa-compliant-transcription">HIPAA-compliant transcription</a>. What on-device vs cloud vs BYOK means for clinical speech: <a href="/en/blog/medical-voice-recognition">medical voice recognition</a>.</p>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux. Keep cloud modes off when audio must stay on the workstation.</p>

<h2>FAQ</h2>

<h3>What are medical dictation examples?</h3>
<p>Spoken templates for the notes clinicians actually produce: SOAP, letters, imaging impressions, discharge summaries. The blocks on this page are fictional samples for structure and punctuation practice, not real records.</p>

<h3>How do I dictate a SOAP note?</h3>
<p>Say the heading, then the paragraph, then “new paragraph,” then the next heading. Put the cursor in the chart field first. A dedicated app with custom vocabulary is more reliable than OS dictation for drug names and laterality.</p>

<h3>Can I use these templates in HyperWhisper?</h3>
<p>Yes as a speaking outline. HyperWhisper pastes what you said (plus optional formatting) into the app in front of you. It does not ship these templates as AutoText. Review the output before it is a record.</p>

<h3>Is this HIPAA-compliant medical transcription?</h3>
<p>No. These examples are not a transcription service. HyperWhisper is not offered as HIPAA-compliant and does not sign a BAA. Local models keep audio on the device after you download them; that is not a HIPAA certification. See <a href="/en/blog/hipaa-compliant-transcription">HIPAA-compliant transcription</a>.</p>
`;

export const medicalDictationExamples: BlogPost = {
  locale: "en",
  slug: "medical-dictation-examples",
  frontMatter: {
    title: "Medical Dictation Examples: SOAP Notes & Letters ({{YEAR}})",
    description:
      "Medical dictation examples: SOAP notes, letters, imaging, and discharge templates. On-device workflow. HyperWhisper is not HIPAA-compliant.",
    date: "2026-12-23T16:00:00.000Z",
    tags: ["Medical", "Dictation", "Examples", "HIPAA"],
    slug: "medical-dictation-examples",
  },
  content: "",
  html,
};

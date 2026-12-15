import type { BlogPost } from "@/src/content/blog";

// Definition: Wikipedia "Speaker recognition" — identification ("who is
// speaking?") vs verification/authentication (1:1 claim check) vs
// diarisation (when the same speaker is speaking). NVIDIA NeMo Speaker
// Recognition user guide (docs.nvidia.com/nemo-framework/.../speaker_recognition/intro.html)
// — identification vs verification, text-independent embeddings, TitaNet /
// ECAPA_TDNN / SpeakerNet, cosine similarity; checkpoints page documents
// speaker_identification_infer.py (enrollment + test manifests) and
// EncDecSpeakerLabelModel.verify_speakers. NIST SRE series since 1996:
// sre.nist.gov and nist.gov/.../nist-2024-speaker-recognition-evaluation-sre24.
// Azure AI Speaker Recognition REST docs historically defined the same 1:N /
// 1:1 split; Microsoft Q&A (staff, Nov 2025) states the service retired
// 30 September 2025 — do not present it as a live API. HyperWhisper:
// docs/models.mdx and docs/file-transcription.mdx — Transcribe File returns
// text; diarization fields are not requested. Do not claim HyperWhisper
// identifies, verifies, or labels speakers. Invent no EER / accuracy %.
// Re-read those sources before editing a claim.
const html = `
<p><strong>Updated December 15, 2026.</strong> <strong>Speaker identification</strong> answers a different question from <a href="/en/blog/speaker-diarization">speaker diarization (diarisation)</a>. Identification (also called <strong>automatic speaker identification</strong> or <strong>speaker ID</strong>) asks <strong>who is this person</strong> — a name from an enrolled gallery. <strong>Biometric speaker verification</strong> (speaker authentication) is the 1:1 check: is this the claimed speaker? Diarization only answers <strong>who spoke when</strong>, with generic labels such as Speaker 0 / Speaker 1. None of those tasks transcribe the words.</p>

<p><a href="/en/download">HyperWhisper</a> is a desktop dictation app for Mac, Windows, and Linux. It turns one speaker’s voice (or an imported file) into text. It does <strong>not</strong> identify speakers, verify a voiceprint, or attach speaker labels. Use this page for the identification / verification definition, the current toolkits, and how to identify speakers in a recording. Use HyperWhisper when the job is typing by voice. <a href="/en/download">Download HyperWhisper</a>.</p>

<table>
  <thead>
    <tr>
      <th>Term</th>
      <th>Question</th>
      <th>Needs enrolled voices?</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Speaker identification</td>
      <td>Who is this person? (1:N match against a gallery)</td>
      <td>Yes — a roster of voiceprints</td>
    </tr>
    <tr>
      <td>Speaker verification / biometric speaker verification</td>
      <td>Is this the claimed speaker? (1:1 accept or reject)</td>
      <td>Yes — one enrolled template</td>
    </tr>
    <tr>
      <td><a href="/en/blog/speaker-diarization">Speaker diarization / diarisation</a></td>
      <td>Who spoke when? (Speaker A, then Speaker B)</td>
      <td>No — labels are anonymous</td>
    </tr>
    <tr>
      <td>Speech-to-text (ASR)</td>
      <td>What was said?</td>
      <td>No</td>
    </tr>
  </tbody>
</table>

<h2>What speaker identification is</h2>

<p><a href="https://en.wikipedia.org/wiki/Speaker_recognition">Wikipedia’s speaker recognition page</a> defines speaker recognition as identifying a person from characteristics of their voice. It splits two applications:</p>

<ul>
  <li><strong>Identification</strong> — an unknown voice is compared with <em>multiple</em> stored templates (1:N). The output is a best match, a ranked list, or “unknown.”</li>
  <li><strong>Verification</strong> (also called speaker authentication) — the speaker <em>claims</em> an identity, and the system checks that one template (1:1). The output is accept or reject, usually with a score.</li>
</ul>

<p>Both need an <strong>enrollment</strong> step: record consented speech and store a voiceprint (today, almost always a fixed-length embedding, not the raw wav). Systems are <strong>text-dependent</strong> (same passphrase at enrollment and test) or <strong>text-independent</strong> (everyday speech). Identification products are usually text-independent so they can run on meeting audio without a passphrase.</p>

<p><strong>Speaker recognition</strong> is the umbrella. It is not speech recognition (ASR), and it is not diarization. A transcript can have the right words and the wrong name, or the right turns and no names at all.</p>

<h2>Speaker identification vs diarization</h2>

<p>People searching <strong>identify speakers in a recording</strong> often want names on a conference transcript. That is two stacked jobs:</p>

<ol>
  <li><strong>Diarize</strong> the mixed audio — cut turns and cluster them as Speaker 0, Speaker 1. See <a href="/en/blog/speaker-diarization">speaker diarization (diarisation)</a>.</li>
  <li><strong>Identify</strong> each cluster against enrolled voiceprints if you have them. Without enrollment, you still only have Speaker 0 / Speaker 1.</li>
</ol>

<p>Diarization does not need a roster. Identification does. If two people share one laptop microphone, you cannot skip step 1 and hope a name matcher will split them. If each participant is already on a separate stream (Recall.ai’s “perfect diarization” method, documented on the diarization page), you may not need mixed-audio clustering at all — but you still need enrollment, or a meeting roster from the conferencing app, to put a legal name on the turn.</p>

<h2>How speaker identification and verification work</h2>

<p><a href="https://docs.nvidia.com/nemo-framework/user-guide/latest/nemotoolkit/asr/speaker_recognition/intro.html">NVIDIA NeMo’s speaker recognition guide</a> states the modern pipeline: convert an unconstrained utterance into a fixed-length <strong>speaker embedding</strong>, then classify or compare those vectors. NeMo’s open-source models for this job include <strong>TitaNet</strong>, <strong>ECAPA_TDNN</strong>, and <strong>SpeakerNet</strong>. Identification typically trains (or fine-tunes) on a known set of speaker labels. Verification trains an embedding extractor and scores a pair with cosine similarity. NeMo’s checkpoints page documents <code>speaker_identification_infer.py</code> (enrollment manifest + test manifest, cosine-similarity or neural backend) and <code>EncDecSpeakerLabelModel.verify_speakers</code> for a two-file 1:1 check.</p>

<p>That is the same shape as most production systems: enroll → embed → score → threshold. A voiceprint is biometric data. Treat enrollment, storage, and deletion as a privacy review, not a model-card footnote.</p>

<h2>How to identify speakers in a recording</h2>

<ol>
  <li>Decide whether you need <strong>names</strong> (identification) or only <strong>turn labels</strong> (diarization). Most “who said what in this Zoom” jobs start as diarization.</li>
  <li>Prefer per-person audio when you can (separate tracks, not one room mic).</li>
  <li>If the file is mixed, run a diarizer (pyannote, NVIDIA NeMo Sortformer / MSDD, or a cloud STT API with diarization enabled). Details and official links: <a href="/en/blog/speaker-diarization">speaker diarization</a>.</li>
  <li>If you have consented enrollment audio for the people who should appear, extract embeddings for each cluster and score them against the gallery (NeMo’s identification script is one open-source path).</li>
  <li>Leave low-confidence clusters unlabeled. A wrong name is worse than “Speaker 2.”</li>
</ol>

<p><strong>Whisper</strong> transcribes. It does not identify speakers. Pairing Whisper (or another ASR model) with a separate diarizer or embedding model is a common glue job; it is not a Whisper feature, and it is not a HyperWhisper feature.</p>

<h2>How accurate is speaker detection in conference recordings?</h2>

<p>There is no single official “speaker detection %” for conference audio. The score depends on the task:</p>

<ul>
  <li><strong>Diarization error rate (DER)</strong> — missed speech, false speech, and wrong-speaker time on a mixed recording. That is the usual score when the question is “how accurate is speaker detection in conference recordings?” See the diarization page for DER; this page does not copy stale leaderboard numbers.</li>
  <li><strong>Closed-set identification accuracy</strong> — how often the system picks the right enrolled name, given a known roster. The number collapses if an unknown speaker can appear.</li>
  <li><strong>Equal error rate (EER)</strong> — the verification operating point where false accepts and false rejects match. NIST’s <a href="https://sre.nist.gov/">Speaker Recognition Evaluation</a> series has scored text-independent speaker detection since 1996; <a href="https://www.nist.gov/itl/tted/mltg/nist-2024-speaker-recognition-evaluation-sre24">SRE24</a> is the latest published plan (conversational telephone speech and audio-from-video). Read NIST’s tables; they are not a conference-room guarantee.</li>
</ul>

<p>Conference recordings are a hard acoustic scene: overlap, far-field mics, one laptop for three people, packet loss, and short backchannels (“yeah”). A clean VoxCeleb-style clip is not that scene. Test on your own rooms. This page does not invent an accuracy percentage.</p>

<h2>Speaker identification models and APIs</h2>

<p>Facts below are from each project’s own docs, not a third-party leaderboard.</p>

<table>
  <thead>
    <tr>
      <th>Tool</th>
      <th>Kind</th>
      <th>What the official docs say</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td><a href="https://docs.nvidia.com/nemo-framework/user-guide/latest/nemotoolkit/asr/speaker_recognition/intro.html">NVIDIA NeMo speaker recognition</a></td>
      <td>Open-source toolkit</td>
      <td>Identification (“what is the identity of the speaker?”) and verification (“is the speaker who they claim to be?”). Pretrained embedding models: TitaNet, ECAPA_TDNN, SpeakerNet. Inference: enrollment/test manifests, or <code>verify_speakers</code> for a pair.</td>
    </tr>
    <tr>
      <td><a href="/en/blog/speaker-diarization">pyannote / NeMo diarization / cloud STT diarize flags</a></td>
      <td>Diarization, not identification</td>
      <td>Who spoke when, with anonymous labels. Use these when the recording has no enrolled gallery. They do not name the person.</td>
    </tr>
    <tr>
      <td><a href="https://sre.nist.gov/">NIST SRE</a></td>
      <td>Evaluation series</td>
      <td>Text-independent speaker recognition evaluations since 1996. Use the current evaluation plan for tasks and metrics. Not a product you install.</td>
    </tr>
    <tr>
      <td>Azure AI Speaker Recognition</td>
      <td>Retired cloud API</td>
      <td>Microsoft’s REST docs defined text-independent identification (up to 50 candidate profiles) and verification (accept/reject plus a score). Microsoft staff on <a href="https://learn.microsoft.com/en-us/answers/questions/5606057/enable-speaker-recognition-text-independent">Microsoft Q&amp;A</a> state the service retired on 30 September 2025. Do not build on it. Azure Speech still documents <em>diarization</em> (anonymous speakers), which is a different feature.</td>
    </tr>
  </tbody>
</table>

<h2>Does HyperWhisper do speaker identification?</h2>

<p>No. HyperWhisper is built for <strong>dictation</strong>: one person speaking into the frontmost app, or <a href="/docs/file-transcription">Transcribe File</a> on a recording. The result is text. It does not enroll voiceprints, it does not run biometric speaker verification, and it does not attach Speaker 1 / Speaker 2 labels. Some cloud engines HyperWhisper can call document speaker diarization upstream; HyperWhisper’s own docs state that it does <strong>not</strong> request those fields. Your transcript is the words, not a name.</p>

<p>If you need labelled meeting turns, use a diarization toolkit. If you need names, add an identification / verification system with consented enrollment. If you need a desktop speech-to-text app on Mac, Windows, or Linux, <a href="/en/download">download HyperWhisper</a>.</p>

<h2>FAQ</h2>

<h3>What is the difference between speaker identification and speaker diarization?</h3>
<p>Identification names a known person (enrollment required). Diarization only answers who spoke when, with generic labels. Same audio can need both. Details: <a href="/en/blog/speaker-diarization">speaker diarization (diarisation)</a>.</p>

<h3>What is biometric speaker verification?</h3>
<p>A 1:1 check that the voice matches one claimed identity — accept or reject, usually with a similarity score. It is not a 1:N search, and it is not diarization. Wikipedia and NVIDIA NeMo both use this split.</p>

<h3>How do I identify speakers in a recording?</h3>
<p>Diarize mixed audio first, then score each cluster against enrolled voiceprints if you have them. Without enrollment you get Speaker A / Speaker B, not names. Whisper alone will not do it.</p>

<h3>How accurate is speaker detection in conference recordings?</h3>
<p>Score diarization with DER on your own rooms. Overlap, far-field mics, and shared laptops dominate errors. Do not copy a lab EER onto a conference file. This page publishes no percentage.</p>

<h3>Does Whisper do speaker identification?</h3>
<p>No. OpenAI Whisper is speech-to-text. Some pipelines pair it with a separate diarizer or embedding model. HyperWhisper does not.</p>

<h3>Does HyperWhisper identify speakers in a meeting file?</h3>
<p>No. Transcribe File returns text without names or speaker labels. Use a speaker-recognition toolkit for identification, and a diarizer for who-spoke-when.</p>
`;

export const speakerIdentification: BlogPost = {
  locale: "en",
  slug: "speaker-identification",
  frontMatter: {
    title: "Speaker Identification vs Diarization: Who Is This",
    description:
      "Speaker identification names who is speaking. Distinct from diarization (who spoke when). Biometric verification and identifying speakers in a recording.",
    date: "2026-12-15T18:00:00.000Z",
    tags: ["Speaker identification", "Speaker verification", "Speaker diarization"],
    slug: "speaker-identification",
  },
  content: "",
  html,
};

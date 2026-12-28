import type { BlogPost } from "@/src/content/blog";

// Definition: Wikipedia "Speaker diarisation" (also diarization) —
// "who spoke when?"; segmentation + clustering.
// Open-source models: pyannote.audio README (github.com/pyannote/pyannote-audio)
// community-1 / precision-2 pipelines, DER on named datasets (no numbers copied
// here; they change). NVIDIA NeMo Speaker Diarization user guide
// (docs.nvidia.com/nemo-framework/.../speaker_diarization/intro.html) —
// Sortformer end-to-end and cascaded VAD + TitaNet embeddings + clustering +
// MSDD/TS-VAD. Cloud APIs from vendor docs, re-read 2026-12-13:
// Google Cloud STT v2 multiple-voices (diarizationConfig min/max speaker count);
// Amazon Transcribe diarization (ShowSpeakerLabels, max 30, spk_0…spk_29);
// Deepgram diarization (diarize_model=latest; speaker per word).
// "Perfect diarization" is Recall.ai's separate-stream method
// (docs.recall.ai/docs/diarization), not a general academic term.
// HyperWhisper: docs/models.mdx (MAI-Transcribe 2 diarization is not requested;
// transcript is text only) and docs/choosing-a-provider.mdx (Muse catalog marks
// diarization, but the app returns transcript text and does not expose turn
// metadata). Dictation / Transcribe File — no speaker labels in the UI.
// Do not claim HyperWhisper labels speakers. Re-read those sources before
// editing a claim.
const html = `
<p><strong>Updated December 13, 2026.</strong> <strong>Speaker diarization</strong> (British spelling: <strong>speaker diarisation</strong>) is the process of splitting a recording into stretches that belong to the same voice, then labelling those stretches Speaker 0, Speaker 1, and so on. It answers one question: <strong>who spoke when?</strong> It does not transcribe the words (that is speech-to-text) and it does not name the person (that is <a href="/en/blog/speaker-identification">speaker identification</a>). The two spellings are the same task.</p>

<p><a href="/en/download">HyperWhisper</a> is a desktop dictation app for Mac, Windows, and Linux. It turns one speaker’s voice (or an imported file) into text. It does <strong>not</strong> attach speaker labels. Use this page for the definition, the current models, and the APIs that actually diarize. Use HyperWhisper when the job is typing by voice, not meeting speaker attribution. <a href="/en/download">Download HyperWhisper</a>.</p>

<table>
  <thead>
    <tr>
      <th>Term</th>
      <th>What it means</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Speaker diarization / diarisation</td>
      <td>Who spoke when — generic labels such as Speaker A / Speaker B</td>
    </tr>
    <tr>
      <td>Speech-to-text (ASR)</td>
      <td>What was said — words, not speakers</td>
    </tr>
    <tr>
      <td><a href="/en/blog/speaker-identification">Speaker identification</a></td>
      <td>Which known person it is (a voiceprint / enrollment step)</td>
    </tr>
    <tr>
      <td>Perfect diarization</td>
      <td>Recall.ai’s name for transcribing each meeting participant’s separate audio stream, not mixed audio</td>
    </tr>
  </tbody>
</table>

<h2>What speaker diarization (diarisation) is</h2>

<p><a href="https://en.wikipedia.org/wiki/Speaker_diarisation">Wikipedia’s speaker diarisation page</a> defines it as partitioning an audio stream into homogeneous segments according to who is speaking. Practically, a pipeline:</p>

<ol>
  <li><strong>Voice activity detection (VAD)</strong> — mark speech vs silence or noise.</li>
  <li><strong>Segmentation</strong> — cut the speech into chunks that likely belong to one person.</li>
  <li><strong>Speaker embeddings</strong> — turn each chunk into a vector that captures voice characteristics.</li>
  <li><strong>Clustering</strong> — group similar vectors and assign a consistent label.</li>
</ol>

<p>End-to-end neural diarizers skip some of those hand-offs: one model maps audio frames to speaker activity. Either way, the output is timestamps plus a speaker index. Combine it with ASR if you also need the words.</p>

<h2>Speaker diarization models and tools</h2>

<p>These are the systems people mean by <strong>speaker diarization models</strong>. Facts below are from each project’s own docs, not a third-party leaderboard.</p>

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
      <td><a href="https://github.com/pyannote/pyannote-audio">pyannote.audio</a></td>
      <td>Open-source Python toolkit</td>
      <td>PyTorch pipelines for speaker diarization. Current README ships <code>pyannote/speaker-diarization-community-1</code> (local, Hugging Face gated weights) and <code>pyannote/speaker-diarization-precision-2</code> (pyannoteAI hosted). The repo reports diarization error rate (DER) on public sets such as AMI, DIHARD 3, and CALLHOME — read the table there; this page does not copy numbers that go stale.</td>
    </tr>
    <tr>
      <td><a href="https://docs.nvidia.com/nemo-framework/user-guide/latest/nemotoolkit/asr/speaker_diarization/intro.html">NVIDIA NeMo</a></td>
      <td>Open-source Speech AI toolkit</td>
      <td>Two families: <strong>Sortformer</strong> (end-to-end transformer, arrival-time speaker indexes) and a <strong>cascaded</strong> stack — VAD, speaker embeddings (TitaNet), clustering, then a neural diarizer (MSDD / target-speaker VAD). Checkpoints and inference configs live in the NeMo speaker-diarization guide.</td>
    </tr>
    <tr>
      <td><a href="https://cloud.google.com/speech-to-text/v2/docs/multiple-voices">Google Cloud Speech-to-Text</a></td>
      <td>Cloud API</td>
      <td>Speaker diarization is a recognition feature. Set <code>diarizationConfig.minSpeakerCount</code> and <code>maxSpeakerCount</code>. Words in the final result carry a speaker tag. Available on <code>speech:recognize</code> and streaming; check Google’s language-support page for your locale.</td>
    </tr>
    <tr>
      <td><a href="https://docs.aws.amazon.com/transcribe/latest/dg/diarization.html">Amazon Transcribe</a></td>
      <td>Cloud API</td>
      <td>Enable speaker partitioning with <code>ShowSpeakerLabels=true</code> and <code>MaxSpeakerLabels</code>. Amazon documents a maximum of 30 unique speakers (<code>spk_0</code> through <code>spk_29</code>) and a <code>speaker_labels</code> block with timestamps.</td>
    </tr>
    <tr>
      <td><a href="https://developers.deepgram.com/docs/diarization">Deepgram</a></td>
      <td>Cloud API</td>
      <td>Enable with <code>diarize_model=latest</code> (recommended) or pin <code>v1</code> / <code>v2</code>. Each word gets a <code>speaker</code> index; batch also returns <code>speaker_confidence</code>. Streaming supports the v1 diarizer; v2 is batch-only. Compatible with Nova models; Whisper is not.</td>
    </tr>
  </tbody>
</table>

<p>Other hosted speech APIs (AssemblyAI, ElevenLabs Scribe, OpenAI’s separate <code>gpt-4o-transcribe-diarize</code> model, and similar) document their own diarize flags. Read that vendor’s current reference before you ship; HyperWhisper does not turn those flags on for you.</p>

<h2>How diarization is measured (DER)</h2>

<p>The usual score is <strong>diarization error rate (DER)</strong>. NIST’s rich-transcription evaluations popularised it. In outline, DER is the fraction of speaking time that was missed, falsely marked as speech, or assigned to the wrong speaker, relative to a human reference. Lower is better. pyannote’s README scores pipelines with DER on named datasets.</p>

<p>DER is not Word Error Rate. A transcript can have the right words and the wrong speaker, or the right speakers and mangled words. Score them separately. Overlap (two people talking at once), similar voices, short backchannels (“yeah”), and distant mics are the usual failure modes — not a single “accuracy %” on a homepage.</p>

<h2>What “perfect diarization” means</h2>

<p>In Google results, <strong>perfect diarization</strong> is usually <a href="https://docs.recall.ai/docs/diarization">Recall.ai’s product term</a>: transcribe each meeting participant’s <em>separate</em> audio stream instead of one mixed track. That can assign speech to named participants when each person is on their own device. Recall’s own docs say it does <strong>not</strong> split two people who share one microphone; that still needs ordinary (machine) diarization, which Recall calls hybrid when combined with per-stream transcription.</p>

<p>It is not a claim that any model is error-free, and it is not a HyperWhisper feature.</p>

<h2>Does HyperWhisper do speaker diarization?</h2>

<p>No. HyperWhisper is built for <strong>dictation</strong>: one person speaking into the frontmost app, or <a href="/docs/file-transcription">Transcribe File</a> on a recording. The result is text. Some cloud engines HyperWhisper can call (for example Microsoft MAI-Transcribe 2 and Meta Muse) document speaker diarization upstream. HyperWhisper’s own docs state that it does <strong>not</strong> request those fields, and that Muse turn metadata is not shown in the app. Your transcript is the words, not Speaker 1 / Speaker 2.</p>

<p>If you need labelled meeting turns, use pyannote, NeMo, or a cloud STT API with diarization enabled. If you need a desktop speech-to-text app on Mac, Windows, or Linux, <a href="/en/download">download HyperWhisper</a>.</p>

<h2>FAQ</h2>

<h3>Is speaker diarisation the same as speaker diarization?</h3>
<p>Yes. Diarisation is the British spelling; diarization is the US spelling. Same task: who spoke when.</p>

<h3>What are the main speaker diarization models?</h3>
<p>Open-source: <a href="https://github.com/pyannote/pyannote-audio">pyannote.audio</a> pipelines and <a href="https://docs.nvidia.com/nemo-framework/user-guide/latest/nemotoolkit/asr/speaker_diarization/intro.html">NVIDIA NeMo</a> Sortformer / MSDD. Hosted: Google Cloud Speech-to-Text, Amazon Transcribe, Deepgram, and other STT APIs that expose a diarize flag. Whisper by itself is speech-to-text, not a diarizer.</p>

<h3>Does Whisper do speaker diarization?</h3>
<p>OpenAI Whisper transcribes. It does not assign speaker labels. Some products pair Whisper (or another ASR model) with a separate diarizer such as pyannote.</p>

<h3>Can HyperWhisper label speakers in a meeting file?</h3>
<p>No. Transcribe File returns text without speaker labels. Use a diarization toolkit or a cloud API that you configure for diarization.</p>
`;

export const speakerDiarization: BlogPost = {
  locale: "en",
  slug: "speaker-diarization",
  frontMatter: {
    title: "Speaker Diarization (Diarisation): Who Spoke When",
    description:
      "Speaker diarization (diarisation) answers who spoke when. How it works, DER, and models: pyannote, NVIDIA NeMo, Google, AWS, Deepgram.",
    date: "2026-12-13T18:00:00.000Z",
    tags: ["Speaker diarization", "Speech to text", "Diarisation"],
    slug: "speaker-diarization",
  },
  content: "",
  html,
};

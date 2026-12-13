import type { BlogPost } from "@/src/content/blog";

// WER definition: Wikipedia Word error rate and Hugging Face evaluate WER
// (github.com/huggingface/evaluate metrics/wer) — WER = (S+D+I)/N after
// word-level Levenshtein alignment. NIST sclite (usnistgov/SCTK) scores the
// same substitution / deletion / insertion buckets. Do not invent WER
// percentages or vendor leaderboard numbers.
// Noisy audio / equipment: HyperWhisper docs/hallucinations.mdx (mic 6–12
// inches, dedicated mic, input level, cloud vs local for noise) and
// docs/models.mdx (ElevenLabs Scribe v2 documented for noisy audio).
// Clinical evaluation: methodology only. HyperWhisper is not HIPAA-certified
// and does not sign a BAA (docs/data-privacy.mdx, the HIPAA code post).
// ElevenLabs Scribe v2 Medical is BYOK on macOS/Windows per docs/models.mdx —
// a model option, not a compliance claim.
// Re-read those sources before editing a claim.
const html = `
<p><strong>Updated December 13, 2026.</strong> <strong>How is speech-to-text accuracy measured?</strong> With <strong>Word Error Rate (WER)</strong>. Align the system’s transcript with a human reference, then count substitutions (wrong word), deletions (missed word), and insertions (extra word). <a href="https://en.wikipedia.org/wiki/Word_error_rate">Wikipedia’s Word error rate page</a> and the <a href="https://github.com/huggingface/evaluate/blob/main/metrics/wer/README.md">Hugging Face evaluate WER metric</a> use the same formula:</p>

<p><code>WER = (S + D + I) / N</code></p>

<p><code>S</code>, <code>D</code>, and <code>I</code> are substitutions, deletions, and insertions. <code>N</code> is the number of words in the reference (<code>N = S + D + C</code>, where <code>C</code> is correct words). Lower is better. A WER of 0 means the hypothesis matches the reference. Because insertions are in the numerator, WER can exceed 1.0. <strong>Speech recognition accuracy</strong> in papers is usually this number (or <code>1 − WER</code>), not a marketing “% accurate” with no test set.</p>

<p><a href="/en/download">HyperWhisper</a> is a desktop speech-to-text app for Mac, Windows, and Linux. This page is how to measure and improve accuracy. It does not publish a HyperWhisper WER. <a href="/en/download">Download HyperWhisper</a> if you want local dictation and optional cloud models you can score on your own audio.</p>

<table>
  <thead>
    <tr>
      <th>Error</th>
      <th>What happened</th>
      <th>Why it hurts</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Substitution</td>
      <td>Wrong word in that slot</td>
      <td>Names, drugs, SKUs, and “not” → “now”</td>
    </tr>
    <tr>
      <td>Deletion</td>
      <td>A spoken word is missing</td>
      <td>Negation and short function words vanish</td>
    </tr>
    <tr>
      <td>Insertion</td>
      <td>A word nobody said</td>
      <td>Noise and hallucination add fluent junk</td>
    </tr>
  </tbody>
</table>

<h2>How is speech-to-text accuracy measured?</h2>

<p>Build a reference transcript by hand (or have a second annotator check it). Run the same audio through the system. Align at the word level (NIST <a href="https://github.com/usnistgov/SCTK">sclite</a> and Hugging Face <code>evaluate.load("wer")</code> both do this). Report WER on that set. Optionally split WER by names, numbers, and domain terms — overall WER can look fine while the words you care about fail.</p>

<p><strong>Character Error Rate (CER)</strong> is the same idea at character level. Use it when a single letter or digit changes the meaning (serial numbers, codes) or when the language has no clear word boundaries. WER remains the default for English speech-to-text.</p>

<p>A headline “95% accurate” without a named test set, a scoring tool, and a rule for fillers and punctuation is not WER. NIST’s language-technology cookbook treats WER as the standard speech-to-text metric because it is simple and splits errors into substitutions, deletions, and insertions.</p>

<h2>How to improve speech-to-text accuracy for noisy audio</h2>

<p>Fix the signal first, then the model. Background noise and a distant laptop mic hurt every engine — cloud and on-device.</p>

<ol>
  <li><strong>Get closer to the mic.</strong> HyperWhisper’s own troubleshooting guide says 6–12 inches from the mouth, and a USB or headset microphone instead of the built-in laptop mic.</li>
  <li><strong>Kill competing noise.</strong> Close windows, pause fans if you can, do not type while recording, mute notifications. Soft rooms (carpet, curtains) reduce echo that smears consonants.</li>
  <li><strong>Set input level.</strong> Aim for a healthy meter without clipping. On a Mac, HyperWhisper can raise microphone volume when a recording starts (Settings → Sound).</li>
  <li><strong>Prefer batch over live when the file can wait.</strong> Streaming has to commit with less future context. A full-file pass is usually cleaner for a noisy recording you already have.</li>
  <li><strong>Add custom vocabulary</strong> for names and jargon the noise will otherwise map to common words. See <a href="/docs/vocabulary">custom vocabulary</a>.</li>
  <li><strong>Switch model family for the session.</strong> HyperWhisper documents cloud engines (ElevenLabs Scribe v2, Deepgram Nova-3, Grok STT) as usually more accurate than local Whisper/Parakeet/Nemotron on noise and accents. Local models stay on the device. There is no single WER on this page for either path — score them on <em>your</em> noisy clips.</li>
</ol>

<p>Channel trick: if each speaker has a separate track, transcribe the tracks separately. Mixing them and hoping diarization will sort it out is a recovery step, not a substitute for capture. HyperWhisper does not apply speaker diarization; see <a href="/en/blog/speaker-diarization">speaker diarization (diarisation)</a>.</p>

<h2>What equipment improves speech-to-text accuracy?</h2>

<p>The microphone and how you use it, not a special “accuracy gadget.” In order of return:</p>

<ul>
  <li><strong>Headset or boom mic</strong> — stable distance, less room.</li>
  <li><strong>USB microphone</strong> at a fixed position, 6–12 inches away — HyperWhisper’s docs give Blue Yeti and Audio-Technica ATR2100x as examples, not as a ranked list.</li>
  <li><strong>Avoid Bluetooth when you can</strong> — extra compression and connection delay. If you must use it on a Mac, HyperWhisper’s “keep microphone warm” setting reduces push-to-talk delay; it does not undo codec loss.</li>
  <li><strong>Quiet room and no keyboard</strong> — cheaper than a new model.</li>
</ul>

<p>A better model on a bad mic still hears the keyboard. Equipment does not replace a domain test set.</p>

<h2>What factors affect speech to text accuracy?</h2>

<p>The usual stack, from capture to text:</p>

<table>
  <thead>
    <tr>
      <th>Factor</th>
      <th>What changes</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Acoustics</td>
      <td>Distance, noise, echo, clipping, phone/VoIP compression</td>
    </tr>
    <tr>
      <td>Speaker</td>
      <td>Accent, pace, overlap, quiet speech</td>
    </tr>
    <tr>
      <td>Language and domain</td>
      <td>Whether the model expects the terms you say</td>
    </tr>
    <tr>
      <td>Mode</td>
      <td>Streaming vs batch; how much future audio the decoder sees</td>
    </tr>
    <tr>
      <td>Vocabulary / biasing</td>
      <td>Hints for names, drugs, product codes</td>
    </tr>
    <tr>
      <td>Post-processing</td>
      <td>Punctuation and cleanup can hide or invent errors — score both raw and cleaned output</td>
    </tr>
  </tbody>
</table>

<p><strong>Realtime transcription accuracy</strong> is usually worse than a batch pass on the same audio because the system cannot revise earlier words as freely. If live captions matter more than a final record, accept that trade-off and score streaming separately from file transcription.</p>

<h2>How do I evaluate a clinical speech-to-text API for accuracy?</h2>

<p>Treat accuracy and compliance as two checklists. A low WER is not a BAA.</p>

<ol>
  <li><strong>Build a clinical test set you own.</strong> Real dictation or visit audio (de-identified if that is your protocol), with a clinician-checked reference. Include drug names, dosages, laterality, and abbreviations that actually appear in your notes. Do not rely on a vendor demo or a public LibriSpeech number.</li>
  <li><strong>Score WER and a clinical-term error rate.</strong> Overall WER can look acceptable while “50 mg” becomes “15 mg.” Tally substitutions on medications, numbers, and proper nouns as their own rows.</li>
  <li><strong>Hold the conditions fixed.</strong> Same files, same streaming vs batch mode, same punctuation rules, same language code. Re-run after a model or prompt change.</li>
  <li><strong>Ask where audio goes.</strong> On-device vs vendor cloud, retention, subprocessors, and whether the vendor will sign a Business Associate Agreement if you handle PHI. That is a contract question, not a WER question.</li>
</ol>

<p><a href="/en/download">HyperWhisper</a> can transcribe on-device so the recording never leaves the computer. That is a location-of-audio fact. HyperWhisper, including HyperWhisper Cloud, is <strong>not offered as HIPAA-compliant</strong> and does not sign a BAA. ElevenLabs documents a <strong>Scribe v2 Medical</strong> variant; in HyperWhisper it is bring-your-own-key on macOS and Windows, not HyperWhisper Cloud, and it is still not a HIPAA certification. If your review requires a signed BAA, pick a vendor that will sign one. Details: <a href="/en/blog/hipaa-compliant-transcription">HIPAA-compliant transcription</a>.</p>

<h2>HyperWhisper: measure it on your audio</h2>

<p>HyperWhisper does not publish a single speech-to-text accuracy number. Local Whisper, Parakeet, Nemotron, and Qwen3 ASR run on the device after you download them. Optional HyperWhisper Cloud and bring-your-own-key engines are listed in <a href="/docs/models">Models</a>. ElevenLabs Scribe v2 is the documented Cloud pick for accents, noisy audio, and technical vocabulary — still a qualitative ranking, not a WER table.</p>

<p>To evaluate it the same way you would any API: dictate or import a file, copy the transcript from History, and score WER against your reference. Custom vocabulary and a closer mic are the two changes the docs recommend before you swap models. <a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux.</p>

<h2>FAQ</h2>

<h3>How is speech-to-text accuracy measured?</h3>
<p>Word Error Rate: <code>(substitutions + deletions + insertions) / reference words</code> after aligning the hypothesis with a human transcript. Lower is better. Hugging Face evaluate and NIST sclite both implement this.</p>

<h3>Is speech recognition accuracy the same as WER?</h3>
<p>In research, yes: people report WER or word accuracy <code>1 − WER</code>. A vendor “% accurate” without a test set is not comparable.</p>

<h3>How do I improve accuracy on noisy audio?</h3>
<p>Closer microphone, less room noise, correct input level, custom vocabulary, and (when the file can wait) batch transcription. Then compare a cloud model with a local one on the same clips.</p>

<h3>Does HyperWhisper publish a WER?</h3>
<p>No. Score it on your own recordings. Do not treat any number on this page as a HyperWhisper benchmark — there isn’t one.</p>
`;

export const speechToTextAccuracy: BlogPost = {
  locale: "en",
  slug: "speech-to-text-accuracy",
  frontMatter: {
    title: "Speech to Text Accuracy: Measure and Improve WER",
    description:
      "Speech-to-text accuracy is Word Error Rate (WER). How speech recognition accuracy is measured, improved on noisy audio, and evaluated for clinical APIs.",
    date: "2026-12-13T16:00:00.000Z",
    tags: ["Speech to text", "Word error rate", "Accuracy"],
    slug: "speech-to-text-accuracy",
  },
  content: "",
  html,
};

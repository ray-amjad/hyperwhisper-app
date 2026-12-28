import type { BlogPost } from "@/src/content/blog";

// Whisper is ASR, not TTS: OpenAI "Introducing Whisper" (2022-09-21) and
// github.com/openai/whisper README (speech recognition / translation / language
// ID). TTS is a separate Audio API: developers.openai.com/api/docs/guides/text-to-speech
// (built-in voices; tts-1 / tts-1-hd / gpt-4o-mini-tts). Open-source TTS named
// here: Piper (OHF-Voice/piper1-gpl) and Coqui TTS (idiap/coqui-ai-TTS).
// HyperWhisper ships Whisper and other STT models for dictation on Mac, Windows,
// and Linux (docs/models.mdx); it is not a TTS product. Do not invent prices,
// voice counts beyond the official TTS guide, or HyperWhisper TTS features.
// Re-read those sources before editing a claim.
const html = `
<p><strong>Updated December 11, 2026.</strong> <strong>Whisper TTS</strong> is a search mix-up. <a href="https://openai.com/index/whisper/">OpenAI Whisper</a> is <strong>speech-to-text</strong> (automatic speech recognition). It turns audio into a transcript. It does not speak. There is no Whisper TTS voice. If you want <strong>Whisper text to speech</strong> in the sense of a computer reading text aloud, you need a separate TTS model — usually <a href="https://developers.openai.com/api/docs/guides/text-to-speech">OpenAI’s TTS API voices</a> or an open-source engine such as <a href="https://github.com/OHF-Voice/piper1-gpl">Piper</a> or <a href="https://github.com/idiap/coqui-ai-TTS">Coqui TTS</a>.</p>

<p><a href="/en/download">HyperWhisper</a> uses Whisper and other speech-to-text models for <strong>dictation</strong> on Mac, Windows, and Linux. It transcribes what you say (or an audio file). It does not generate a TTS voice. <a href="/en/download">Download HyperWhisper</a> if the job is typing by voice, not reading text aloud.</p>

<table>
  <thead>
    <tr>
      <th>You searched</th>
      <th>What it actually is</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Whisper TTS / TTS Whisper</td>
      <td>OpenAI Whisper is speech-to-text, not text-to-speech</td>
    </tr>
    <tr>
      <td>Whisper TTS voice / Whisper text to speech voice</td>
      <td>Not a Whisper voice. OpenAI’s separate TTS API has built-in voices such as <code>alloy</code>, <code>marin</code>, and <code>cedar</code></td>
    </tr>
    <tr>
      <td>How to use Whisper</td>
      <td>Transcribe a file with the open-source Whisper CLI, the OpenAI transcriptions API, or a dictation app such as HyperWhisper</td>
    </tr>
    <tr>
      <td>How does Whisper work</td>
      <td>An encoder-decoder Transformer: audio chunks become a spectrogram, then text tokens</td>
    </tr>
  </tbody>
</table>

<h2>Whisper TTS vs text to speech</h2>

<p><strong>Speech-to-text</strong> starts with a microphone or a recording and writes words. <strong>Text-to-speech</strong> starts with written text and outputs audio. Whisper only does the first job. OpenAI documents Whisper as an automatic speech recognition system. The voices people hear in ChatGPT or the Audio API come from a different speech endpoint, not from the Whisper weights.</p>

<p>That is why “Whisper TTS voice” and “text to speech Whisper” rank here: the names sit next to each other in OpenAI’s audio stack, but they are not the same model.</p>

<h2>What people usually mean by Whisper TTS</h2>

<p>When the query is <strong>whisper tts</strong> or <strong>whisper text to speech</strong>, it usually means one of these:</p>

<ul>
  <li><strong>OpenAI TTS API voices</strong> — the <code>/v1/audio/speech</code> endpoint. OpenAI’s text-to-speech guide lists 13 built-in voices: <code>alloy</code>, <code>ash</code>, <code>ballad</code>, <code>coral</code>, <code>echo</code>, <code>fable</code>, <code>nova</code>, <code>onyx</code>, <code>sage</code>, <code>shimmer</code>, <code>verse</code>, <code>marin</code>, and <code>cedar</code>. OpenAI currently recommends <code>marin</code> or <code>cedar</code> for quality. Existing Speech API models include <code>tts-1</code>, <code>tts-1-hd</code>, and <code>gpt-4o-mini-tts</code> (OpenAI has announced a later shutdown for those Speech API models; check the current TTS guide before you ship a new integration).</li>
  <li><strong>Open-source TTS</strong> — local engines that are not Whisper. <a href="https://github.com/OHF-Voice/piper1-gpl">Piper</a> is a fast on-device neural TTS engine. <a href="https://github.com/idiap/coqui-ai-TTS">Coqui TTS</a> is a research/production TTS toolkit with pretrained models including XTTS. Neither is a Whisper “voice pack.”</li>
  <li><strong>A full voice loop</strong> — Whisper (or another ASR model) transcribes you; a TTS model speaks the reply. Two models, one pipeline.</li>
</ul>

<p>This page does not quote TTS prices. OpenAI bills the Speech API separately from Whisper transcription.</p>

<h2>How to use Whisper</h2>

<p>Whisper transcribes audio. Pick the interface that matches the job:</p>

<ol>
  <li><strong>Official open-source CLI</strong> (from <a href="https://github.com/openai/whisper">openai/whisper</a>): install with <code>pip install -U openai-whisper</code> (ffmpeg is required), then <code>whisper audio.mp3 --model turbo</code>. The README’s default <code>turbo</code> checkpoint is aimed at English transcription. For translation into English, use a multilingual size such as <code>medium</code> or <code>large</code> with <code>--task translate</code>.</li>
  <li><strong>Python</strong>: <code>whisper.load_model("turbo")</code> then <code>model.transcribe("audio.mp3")</code>. The same README documents language detection and lower-level decode calls.</li>
  <li><strong>OpenAI API</strong>: send a file to <code>/v1/audio/transcriptions</code>. The hosted <code>whisper-1</code> model is the API wrapper around open-source Whisper V2. OpenAI’s current file-transcription guide recommends <code>gpt-transcribe</code> for new work; <code>whisper-1</code> is documented as deprecated with a later shutdown date. Details: <a href="https://developers.openai.com/api/docs/guides/speech-to-text">File transcription</a>.</li>
  <li><strong>Dictation on a computer</strong>: <a href="/en/download">HyperWhisper</a> runs Whisper (and Parakeet and other on-device models) as a desktop speech-to-text app. Press a shortcut, speak, and the text is pasted into the frontmost app. You can also use <strong>Transcribe File</strong> on a recording. Model list: <a href="/docs/models">Whisper and Parakeet models</a>.</li>
</ol>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux if you want Whisper for dictation without wiring up Python.</p>

<h2>How does Whisper work</h2>

<p>OpenAI describes Whisper as an encoder-decoder <strong>Transformer</strong> trained on 680,000 hours of multilingual, multitask audio collected from the web. In the published approach:</p>

<ul>
  <li>Input audio is split into 30-second chunks and converted to a log-Mel spectrogram.</li>
  <li>An encoder reads that spectrogram.</li>
  <li>A decoder predicts text tokens, plus special tokens that steer the same model toward language identification, timestamps, multilingual transcription, or translation into English.</li>
</ul>

<p>The open-source repo ships several sizes (<code>tiny</code> through <code>large</code>, plus <code>turbo</code>, an optimized <code>large-v3</code> variant). Larger checkpoints need more memory. Whisper’s strength is robustness across accents, noise, and languages, not a built-in speaking voice. Full write-up: <a href="https://openai.com/index/whisper/">Introducing Whisper</a> and the <a href="https://github.com/openai/whisper">Whisper README</a>.</p>

<h2>HyperWhisper: Whisper for dictation, not TTS</h2>

<p><a href="/en/download">HyperWhisper</a> is a desktop speech-to-text app for <strong>Mac, Windows, and Linux</strong>. Local Whisper models (Tiny through Large v3 / Large v3 Turbo) run on the device after you download them from Model Library. Other on-device engines include NVIDIA Parakeet. Optional HyperWhisper Cloud and bring-your-own-key providers are transcription engines, not TTS voices.</p>

<p>If you searched Whisper TTS because you want a computer to talk, use OpenAI’s TTS API or an open-source TTS engine. If you searched it because you want a computer to <em>listen</em> — meetings, notes, dictation into Slack or a code editor — that is HyperWhisper’s job. <a href="/en/download">Download HyperWhisper</a>.</p>

<h2>FAQ</h2>

<h3>Is Whisper TTS a real product?</h3>
<p>No. OpenAI Whisper is speech-to-text. “Whisper TTS” is the usual name for that mix-up, or for pairing Whisper with a separate TTS model.</p>

<h3>Does Whisper have a TTS voice?</h3>
<p>No. The named voices on OpenAI’s Speech API (<code>alloy</code>, <code>marin</code>, <code>cedar</code>, and the rest of the TTS guide’s list) belong to text-to-speech models, not to Whisper.</p>

<h3>How do I use Whisper?</h3>
<p>Install <code>openai-whisper</code> and run <code>whisper your-file.mp3</code>, call the OpenAI transcriptions API, or use a desktop dictation app. In HyperWhisper, download a Whisper model and dictate, or choose Transcribe File. See <a href="/docs/file-transcription">Transcribe a File</a> and <a href="/en/blog/how-to-transcribe-audio-to-text">how to transcribe audio to text</a>.</p>

<h3>How does Whisper work?</h3>
<p>It is an encoder-decoder Transformer. Audio is windowed into 30-second pieces, turned into a spectrogram, encoded, then decoded as text (or as an English translation). It does not synthesize speech.</p>

<h3>Can HyperWhisper do text to speech?</h3>
<p>No. HyperWhisper uses Whisper and other models to turn speech into text on Mac, Windows, and Linux. It is not a TTS app and it is not on the iPhone App Store.</p>
`;

export const whisperTextToSpeech: BlogPost = {
  locale: "en",
  slug: "whisper-text-to-speech",
  frontMatter: {
    title: "Whisper TTS: Speech-to-Text, Not TTS",
    description:
      "Whisper TTS is speech-to-text, not TTS. How Whisper works, how to use it, and real TTS voices (OpenAI TTS API, Piper).",
    date: "2026-12-11T18:00:00.000Z",
    tags: ["Whisper", "Text to speech", "Speech to text"],
    slug: "whisper-text-to-speech",
  },
  content: "",
  html,
};

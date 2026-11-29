import type { BlogPost } from "@/src/content/blog";

// HyperWhisper facts: /docs/language-detection (iOS transcribes with
// HyperWhisper Cloud), /docs/recording-window (Live Activity on iOS 16.1+),
// /docs/vocabulary-cloud-sync (iCloud vocabulary with a Mac),
// /docs/models (on-device models on Mac/Windows/Linux), the public
// /en/download page (macOS, Windows, Linux), README (iOS is a separate app,
// not built from this repo). Competitor apps were checked on the App Store
// and each vendor's site on 2026-11-29. Arc Search is omitted: The Browser
// Company turned off its AI features on 2026-11-23. Do not invent ratings,
// user counts, market-size figures, or competitor prices.
const html = `
<p><strong>Updated November 29, 2026.</strong> The <strong>best AI apps for iPhone</strong> in 2026 are the ones that match the job. <a href="https://apps.apple.com/us/app/chatgpt/id6448311069">ChatGPT</a> is the default general assistant. <a href="https://apps.apple.com/us/app/claude-by-anthropic/id6473753684">Claude</a> is the writing and reasoning alternative. <a href="https://apps.apple.com/us/app/google-gemini/id6477489729">Google Gemini</a> fits a Google account. <a href="https://www.perplexity.ai/iphone">Perplexity</a> is for answers with citations. <a href="/en/download">HyperWhisper</a> is the speech-to-text pick. There is no single winner.</p>

<p>Your iPhone already has Apple Dictation (the keyboard microphone) and, on supported models, Apple Intelligence. The App Store apps below are the extra layer: chat, research, writing, meetings, listening, and dictation. Install one for the task you repeat, not a stack of ten.</p>

<h2>Best AI apps for iPhone compared</h2>

<table>
  <thead>
    <tr>
      <th>App</th>
      <th>Best for</th>
      <th>Where it runs</th>
      <th>Offline?</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>ChatGPT (OpenAI)</td>
      <td>General chat, drafting, voice conversations</td>
      <td>iPhone app (OpenAI)</td>
      <td>No — cloud assistant</td>
    </tr>
    <tr>
      <td>Claude (Anthropic)</td>
      <td>Writing, reasoning, files and voice</td>
      <td>iPhone app (Anthropic)</td>
      <td>No — cloud assistant</td>
    </tr>
    <tr>
      <td>Google Gemini</td>
      <td>Google apps (Gmail, Drive, Search) plus chat</td>
      <td>iPhone app (Google)</td>
      <td>No — cloud assistant</td>
    </tr>
    <tr>
      <td>Microsoft Copilot</td>
      <td>Word, Excel, PowerPoint, Outlook, Teams</td>
      <td>iPhone app (Microsoft)</td>
      <td>No — cloud assistant</td>
    </tr>
    <tr>
      <td>Perplexity</td>
      <td>Research answers with cited sources</td>
      <td>iPhone app (Perplexity)</td>
      <td>No — cloud search</td>
    </tr>
    <tr>
      <td>HyperWhisper</td>
      <td>Dictation and speech to text</td>
      <td>iPhone app plus Mac, Windows, Linux</td>
      <td>On-device models on the computer; HyperWhisper Cloud on iPhone</td>
    </tr>
    <tr>
      <td>Grammarly</td>
      <td>Writing help and dictation in any text field</td>
      <td>iPhone keyboard + companion app</td>
      <td>No — keyboard suggestions go to Grammarly</td>
    </tr>
    <tr>
      <td>Otter</td>
      <td>Meeting and conversation transcripts</td>
      <td>iPhone app (Otter.ai)</td>
      <td>No — cloud transcription</td>
    </tr>
    <tr>
      <td>ElevenReader</td>
      <td>Listening to books, PDFs, and articles</td>
      <td>iPhone app (ElevenLabs)</td>
      <td>Offline listening on a paid plan, per ElevenLabs</td>
    </tr>
    <tr>
      <td>Apple Dictation</td>
      <td>Short messages in the keyboard you already have</td>
      <td>Built into iPhone</td>
      <td>On-device for many languages, depending on the device and settings</td>
    </tr>
  </tbody>
</table>

<h2>ChatGPT — the default general assistant</h2>

<p>OpenAI's <a href="https://apps.apple.com/us/app/chatgpt/id6448311069">ChatGPT iPhone app</a> is the usual starting point: chat, image generation, photo upload, and Advanced Voice Mode, with history synced to the same account. It is free to install. Paid plans exist; check the App Store listing rather than a roundup for current prices. Prompts, files, and voice go to OpenAI's servers. That is fine for drafts and travel ideas. It is the wrong default for confidential recordings.</p>

<h2>Claude — writing and reasoning</h2>

<p><a href="https://apps.apple.com/us/app/claude-by-anthropic/id6473753684">Claude by Anthropic</a> is the other general assistant people actually keep. Anthropic's listing describes writing help, research with citations, file and image upload, and voice. It requires iOS 18. It is free to install, with in-app purchases. Use it when the job is a careful draft or a long reasoning thread, not a Microsoft or Google file.</p>

<h2>Google Gemini and Microsoft Copilot — pick your ecosystem</h2>

<p><a href="https://apps.apple.com/us/app/google-gemini/id6477489729">Google Gemini</a> is the assistant for Gmail, Drive, Calendar, Photos, YouTube, and Search. Google's own listing says it does not currently support iOS device actions such as setting alarms or sending SMS. <a href="https://apps.apple.com/us/app/microsoft-copilot/id541164041">Microsoft Copilot</a> is the assistant for Word, Excel, PowerPoint, Outlook, and Teams. Microsoft's download page is the place to confirm license requirements. If you do not live in those suites, skip both and stay with ChatGPT or Claude.</p>

<h2>Perplexity — answers with sources</h2>

<p><a href="https://www.perplexity.ai/iphone">Perplexity</a> is a research app: ask a question, get a short answer, open the citations. That is the job it lists on its iPhone page. It is not a private notebook and it is not a dictation app. For anything that has to be right (health, finance, legal), open the underlying pages.</p>

<h2>HyperWhisper — dictation and speech to text</h2>

<p>Chatbots turn a prompt into an answer. <a href="/en/download">HyperWhisper</a> turns speech into text you paste. That is a different job, and it is the one this site builds.</p>

<p>The <strong>iOS app</strong> records on the iPhone. On iOS 16.1 and later a Live Activity (Dynamic Island or a lock-screen banner) shows recording and transcription. Transcription on iPhone uses <a href="/docs/language-detection">HyperWhisper Cloud</a> — the audio is uploaded; it is not an on-device speech model. You can keep a Spanish (or other) language on the mode, and you can sync <a href="/docs/vocabulary-cloud-sync">custom vocabulary</a> with a Mac over iCloud. Editor integrations (MCP) are desktop-only.</p>

<p>The <strong>Mac, Windows, and Linux</strong> apps on the public <a href="/en/download">download page</a> are the ones that run local Whisper, Parakeet, and other on-device models with no account. Optional HyperWhisper Cloud credits start at $5. There is no HyperWhisper subscription. Read the <a href="/docs/models">model library</a> before you pick a local engine.</p>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux. Use the iOS app when you want the same product on the iPhone, knowing that path is Cloud transcription.</p>

<h2>Grammarly, Otter, ElevenReader — one specialist each</h2>

<p><a href="https://www.grammarly.com/mobile/ios">Grammarly's iPhone keyboard</a> sits in every text field: spelling, rewrites, and (in current versions) voice dictation with cleanup. It is a third-party keyboard, so you grant Full Access. It is a writing layer, not a meeting recorder.</p>

<p><a href="https://apps.apple.com/us/app/otter-transcribe-voice-notes/id1276437113">Otter</a> records conversations and makes a searchable transcript. Otter's listing names English, Spanish, French, and Japanese. Audio goes to Otter's servers. Use it for meetings and interviews, not for typing into another app.</p>

<p><a href="https://apps.apple.com/us/app/elevenreader-read-books-aloud/id6479373050">ElevenReader</a> (ElevenLabs) is text-to-speech the other way: PDFs, books, and articles become audio. ElevenLabs documents offline listening on a paid plan. It does not transcribe your voice.</p>

<h2>What not to install from last year's lists</h2>

<p>Arc Search is no longer an AI app. The Browser Company turned off Browse for Me and the other AI features on November 23, 2026; the iPhone build remains a browser. Lensa and multi-model playgrounds such as Poe can stay on a home screen if you already use them. They are not the first install for “best AI apps for iPhone.”</p>

<h2>FAQ</h2>

<h3>What is the best AI app for iPhone?</h3>
<p>There is no single best AI app for iPhone. For general chat, start with <a href="https://apps.apple.com/us/app/chatgpt/id6448311069">ChatGPT</a> or <a href="https://apps.apple.com/us/app/claude-by-anthropic/id6473753684">Claude</a>. For cited research, Perplexity. For Microsoft or Google work, Copilot or Gemini. For dictation, Apple Dictation for short messages, or <a href="/en/download">HyperWhisper</a> when you want a dedicated speech-to-text app. Match the app to the job.</p>

<h3>Is ChatGPT the best AI app for iPhone?</h3>
<p>It is the broadest default, and it is the app most people mean. It is not the best meeting recorder (Otter), the best cited-search tool (Perplexity), or the best dictation app (Apple Dictation or HyperWhisper).</p>

<h3>What is the best AI app for iPhone if I only install one?</h3>
<p>ChatGPT, unless your work already lives in Microsoft 365 (Copilot) or Google (Gemini). Add a specialist only when a daily bottleneck remains.</p>

<h3>Does HyperWhisper run on iPhone?</h3>
<p>Yes. The iOS app records on the phone and transcribes with HyperWhisper Cloud. Local Whisper and Parakeet models run on the Mac, Windows, and Linux apps from the <a href="/en/download">download page</a>. Details: <a href="/docs/language-detection">Language &amp; Detection</a> and <a href="/docs/recording-window">the recording window</a>.</p>
`;

export const aiAppsForIphone: BlogPost = {
  locale: "en",
  slug: "ai-apps-for-iphone",
  frontMatter: {
    title: "Best AI Apps for iPhone (2026)",
    description:
      "The best AI apps for iPhone in 2026, by job: ChatGPT, Claude, Gemini, Perplexity, and HyperWhisper for dictation. Pick the app for the task.",
    date: "2026-11-29T12:00:00.000Z",
    tags: ["AI apps for iPhone", "iPhone apps", "AI tools"],
    slug: "ai-apps-for-iphone",
  },
  content: "",
  html,
};

import type { BlogPost } from "@/src/content/blog";

// HyperWhisper facts: public /en/download (macOS, Windows, Linux only),
// README (iOS is a separate WIP app, not built from this repo and not on the
// download page), UserJot "iOS Application" is Planned, and other code posts
// (best-voice-to-text-app, free-speech-to-text-app) state HyperWhisper is not
// a phone app. Docs mention iOS Cloud / Live Activity for an unpublished
// companion — do not claim a public iPhone App Store app. Competitor apps
// were checked on the App Store and each vendor's site on 2026-11-29.
// ChatGPT App Store listing re-checked 2026-12-31: still free to install,
// iOS 18+, voice and image generation; do not quote ratings or prices.
// Arc Search: The Browser Company turned off its AI features on 2026-11-23.
// Do not invent ratings, user counts, market-size figures, or competitor prices.
const html = `
<p><strong>Updated December 31, 2026.</strong> The <strong>best AI apps for iPhone</strong> in {{YEAR}}:</p>
<ul>
  <li><a href="https://apps.apple.com/us/app/chatgpt/id6448311069">ChatGPT</a> — default general assistant (chat, images, voice). Free to install; iOS 18+.</li>
  <li><a href="https://apps.apple.com/us/app/claude-by-anthropic/id6473753684">Claude</a> — writing and reasoning. Free to install; iOS 18+.</li>
  <li><a href="https://apps.apple.com/us/app/google-gemini/id6477489729">Google Gemini</a> — Gmail, Drive, Search. Free to install if you have a Google account.</li>
  <li><a href="https://www.perplexity.ai/iphone">Perplexity</a> — short answers with citations.</li>
  <li><strong>Apple Dictation</strong> — voice typing on the keyboard you already have.</li>
</ul>
<p><a href="/en/download">HyperWhisper</a> is desktop dictation for Mac, Windows, and Linux. It is <strong>not an iPhone App Store app</strong>. There is no single winner. Match the app to the job.</p>

<p>Your iPhone already has Apple Dictation (the keyboard microphone) and, on supported models, Apple Intelligence. The App Store apps below are the extra layer: chat, research, writing, meetings, listening, and dictation. Install one for the task you repeat, not a stack of ten.</p>

<h2>HyperWhisper — voice typing and dictation (Mac, Windows, Linux)</h2>

<p>Chatbots turn a prompt into an answer. <a href="/en/download">HyperWhisper</a> turns speech into text you paste into any app on your computer. That is a different job, and it is the one this site builds.</p>

<p>HyperWhisper is <strong>not an iPhone App Store app</strong>. The public <a href="/en/download">download page</a> ships native apps for <strong>Mac, Windows, and Linux</strong>. Press a shortcut, speak, and the cleaned-up text is pasted where the cursor is — Slack, email, a browser, a code editor. Local Whisper, Parakeet, and other on-device models run with no account; optional HyperWhisper Cloud credits start at $5. There is no HyperWhisper subscription. On the iPhone itself, use Apple Dictation for short messages.</p>

<p>If you searched for the best AI app for iPhone and you also type on a computer, that is the conversion: Apple Dictation on the phone, HyperWhisper on the desk. For the overall dictation roundup, see <a href="/en/blog/best-dictation-software">best dictation software</a>.</p>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux — pick your platform on that page. Local models need no account.</p>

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
      <td>Voice typing / dictation into any desktop app</td>
      <td>Mac, Windows, and Linux (not an iPhone App Store app)</td>
      <td>Yes, with on-device models on the computer</td>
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

<h2>Grammarly, Otter, ElevenReader — one specialist each</h2>

<p><a href="https://www.grammarly.com/mobile/ios">Grammarly's iPhone keyboard</a> sits in every text field: spelling, rewrites, and (in current versions) voice dictation with cleanup. It is a third-party keyboard, so you grant Full Access. It is a writing layer, not a meeting recorder.</p>

<p><a href="https://apps.apple.com/us/app/otter-transcribe-voice-notes/id1276437113">Otter</a> records conversations and makes a searchable transcript. Otter's listing names English, Spanish, French, and Japanese. Audio goes to Otter's servers. Use it for meetings and interviews, not for typing into another app.</p>

<p><a href="https://apps.apple.com/us/app/elevenreader-read-books-aloud/id6479373050">ElevenReader</a> (ElevenLabs) is text-to-speech the other way: PDFs, books, and articles become audio. ElevenLabs documents offline listening on a paid plan. It does not transcribe your voice.</p>

<h2>Best free AI apps for iPhone</h2>

<p>If you searched for the <strong>best free AI app for iPhone</strong>, start with what is already on the phone, then add one free-to-install assistant:</p>

<ul>
  <li><strong>Apple Dictation</strong> (and Apple Intelligence on supported models) — built in, no App Store install. The right free default for short messages and notes.</li>
  <li><strong>ChatGPT</strong> — free to install; a paid plan exists. The broadest free-to-start assistant.</li>
  <li><strong>Claude</strong> — free to install, with in-app purchases. The writing and reasoning alternative.</li>
  <li><strong>Google Gemini</strong> — free to install if you already have a Google account.</li>
  <li><strong>Perplexity</strong> — free to install for cited answers. Check the App Store listing for current paid tiers.</li>
  <li><strong>HyperWhisper</strong> — free desktop voice typing on <a href="/en/download">Mac, Windows, and Linux</a> (local models, no account). It is not a free iPhone app, because it is not an iPhone app.</li>
</ul>

<p>Free-to-install is not the same as unlimited free use. ChatGPT, Claude, Gemini, and Perplexity all have paid plans. This page does not quote those prices; check each listing.</p>

<h2>What not to install from last year's lists</h2>

<p>Arc Search is no longer an AI app. The Browser Company turned off Browse for Me and the other AI features on November 23, 2026; the iPhone build remains a browser. Lensa and multi-model playgrounds such as Poe can stay on a home screen if you already use them. They are not the first install for “best AI apps for iPhone.”</p>

<h2>FAQ</h2>

<h3>What is the best AI app for iPhone?</h3>
<p>There is no single <strong>best AI app for iPhone</strong>. For general chat, start with <a href="https://apps.apple.com/us/app/chatgpt/id6448311069">ChatGPT</a> or <a href="https://apps.apple.com/us/app/claude-by-anthropic/id6473753684">Claude</a>. For cited research, Perplexity. For Microsoft or Google work, Copilot or Gemini. For voice typing on the phone, Apple Dictation. For dedicated dictation on a computer, <a href="/en/download">HyperWhisper</a> on Mac, Windows, or Linux. Match the app to the job.</p>

<h3>What is the best free AI app for iPhone?</h3>
<p>Apple Dictation is the free built-in option. ChatGPT is the usual free-to-install assistant (a paid plan exists). Claude and Gemini are the other free-to-install picks. HyperWhisper is free for local dictation on a computer, not on the iPhone.</p>

<h3>Is ChatGPT the best AI app for iPhone?</h3>
<p>It is the broadest default, and it is the app most people mean. It is not the best meeting recorder (Otter), the best cited-search tool (Perplexity), or the best dictation tool (Apple Dictation on the phone, HyperWhisper on the computer).</p>

<h3>What is the best AI app for iPhone if I only install one?</h3>
<p>ChatGPT, unless your work already lives in Microsoft 365 (Copilot) or Google (Gemini). Add a specialist only when a daily bottleneck remains.</p>

<h3>Does HyperWhisper run on iPhone?</h3>
<p>No public iPhone app is on the <a href="/en/download">download page</a> or the App Store. HyperWhisper is voice typing and dictation for Mac, Windows, and Linux. On iPhone, use Apple Dictation. If you also work at a computer, <a href="/en/download">download HyperWhisper</a> for that machine.</p>
`;

export const aiAppsForIphone: BlogPost = {
  locale: "en",
  slug: "ai-apps-for-iphone",
  frontMatter: {
    title: "Best AI Apps for iPhone ({{YEAR}}): ChatGPT, Claude",
    description:
      "Best AI apps for iPhone in {{YEAR}}: ChatGPT, Claude, Gemini, Perplexity. Apple Dictation for voice. HyperWhisper is desktop dictation, not an iPhone app.",
    date: "2026-12-09T20:00:00.000Z",
    updated: "2026-12-31T12:00:00.000Z",
    tags: ["AI apps for iPhone", "iPhone apps", "AI tools"],
    slug: "ai-apps-for-iphone",
  },
  content: "",
  html,
};

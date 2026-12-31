import type { BlogPost } from "@/src/content/blog";

// Gmail has no native desktop dictation button. Google documents voice
// typing for Google Docs and Slides (support.google.com/docs/answer/4492226,
// re-read 2026-12-23: Chrome, Edge, Safari; the browser controls the
// speech-to-text service) — Gmail is not on that page. Chrome “Talk to type”
// (support.google.com/chrome/answer/18479367, re-read 2026-12-23) works in
// any Chrome text box if you are signed in, not Incognito; Google states
// Chrome collects the voice recording, typed words, and page details;
// voice-edit of selected text is not yet available in Google Workspace apps.
// Apple Dictation: Mac User Guide mh40584 / mh40695 (any text field,
// including a browser). Windows voice typing is Win+H (online speech).
// HyperWhisper facts: messages/en.json, docs/data-privacy.mdx,
// docs/keyboard-shortcuts.mdx, docs/system-requirements.mdx. Default hotkey
// ⌥Space on Mac also matches Chrome Talk to type — mention the conflict.
// Do not invent extension names, ratings, or a Gmail dictation button.
const html = `
<p><strong>Updated December 23, 2026.</strong> <strong>How to dictate in Gmail:</strong> Gmail on a computer has no microphone button in Compose. Google’s voice typing help covers Google Docs and Slides, not Gmail. You still can <strong>dictate in Gmail</strong> because Compose is a text field: use built-in OS dictation, Chrome’s Talk to type, or a system-wide desktop app. <a href="/en/download">HyperWhisper</a> is offline, on-device dictation with a global hotkey that pastes into Gmail’s compose window in any browser or mail app. Email drafts never leave your computer when you use a local model.</p>

<p><a href="/en/download">Download HyperWhisper</a> — free for Mac, Windows, and Linux. Local models, no account, unlimited on-device transcription.</p>

<h2>Why Gmail has no native desktop dictation button</h2>

<p>Gmail’s compose toolbar has formatting, attachments, and (on some accounts) Help me write. Help me write is a typed prompt, not a microphone. Google documents <a href="https://support.google.com/docs/answer/4492226" rel="nofollow noopener" target="_blank">voice typing in Google Docs and Slides</a> (Chrome, Edge, or Safari). That page does not list Gmail. If you open Tools in a Gmail tab, there is no Voice typing item.</p>

<p>So “dictation for Gmail” and “Gmail dictation” are not a missing Gmail setting. They are a question of which listener fills the compose box: the operating system, the browser, an extension, or a desktop app.</p>

<h2>Chrome extensions that request Gmail tab / inbox access</h2>

<p>A Chrome extension that injects a microphone into Gmail usually asks for host access to <code>mail.google.com</code> — wording like “Read and change your data on all mail.google.com sites,” or the broader “Read and change all your data on all websites.” That permission can cover the compose box <em>and</em> the inbox, labels, and other mail in that tab. The extension vendor, not Gmail, then sees whatever the content script can read.</p>

<p>Chrome’s own <a href="https://support.google.com/chrome/answer/18479367" rel="nofollow noopener" target="_blank">Talk to type</a> is not an extension. It is a Gemini-powered Chrome feature that works in any text box in Chrome (including Gmail Compose) if you are signed into Chrome, not in Incognito, and you grant the microphone. Google’s help page is explicit: when you use Talk to type, Chrome collects your voice recording, typed words, and page details to help rewrite and polish the text. You must opt in the first time. Voice-editing of selected text is not yet available in Google Workspace apps, so in Gmail you can dictate new words; you cannot highlight a draft and say “make this more formal” inside Gmail the way you can on some other sites.</p>

<p>Talk to type’s shortcut after first use is <kbd>⌥</kbd>+<kbd>Space</kbd> on Mac and <kbd>Ctrl</kbd>+<kbd>Space</kbd> on Windows and Linux. That Mac shortcut is also HyperWhisper’s default — pick one, or change HyperWhisper’s hotkey in Shortcuts settings.</p>

<p>If the draft must not go to Google’s speech stack or to an extension that can read the inbox, do not use Talk to type or a Gmail extension. Use OS dictation (below) or a local desktop app.</p>

<h2>How to dictate in Gmail with built-in OS dictation</h2>

<p>These listeners sit outside Gmail. They type wherever the cursor is, so click in the <em>body</em> (not To or Subject) first.</p>

<table>
  <thead>
    <tr>
      <th>System</th>
      <th>How</th>
      <th>Where audio goes</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Mac</td>
      <td>System Settings → Keyboard → Dictation. Click in Compose, start Dictation (Microphone key or your shortcut), speak. Stops after 30 seconds of silence</td>
      <td>On-device for many languages on Apple Silicon, if Keyboard settings say so and the language pack is downloaded. Confirm the sentence under Dictation on <em>your</em> Mac. Search boxes can still go to Siri servers</td>
    </tr>
    <tr>
      <td>Windows 10 / 11</td>
      <td>Click in Compose, press <kbd>Win</kbd>+<kbd>H</kbd>, speak. Press it again to stop</td>
      <td>Voice typing uses online speech recognition. Not an offline path</td>
    </tr>
    <tr>
      <td>Windows 11 Voice Access</td>
      <td>Accessibility feature: hands-free control plus dictation</td>
      <td>Designed as an on-device accessibility feature. Not a dedicated dictation app</td>
    </tr>
    <tr>
      <td>iPhone / iPad</td>
      <td>Gmail app or gmail.com in Safari: tap the keyboard microphone</td>
      <td>Apple’s keyboard dictation. Not a desktop workflow</td>
    </tr>
    <tr>
      <td>Android</td>
      <td>Gmail app: Gboard (or your keyboard) microphone</td>
      <td>Depends on the keyboard. Gboard voice typing is a Google keyboard feature, not a Gmail button</td>
    </tr>
    <tr>
      <td>Linux desktop</td>
      <td>GNOME and KDE have no Win+H / Apple Dictation equivalent. Chrome Talk to type works in Chrome if you are signed in</td>
      <td>Talk to type: Chrome collects voice, typed words, and page details. For offline Linux dictation, use a local desktop app</td>
    </tr>
  </tbody>
</table>

<p>Mac setup, punctuation commands, and Apple’s limits: <a href="/en/blog/how-to-use-dictation-on-a-mac">how to use dictation on a Mac</a>. Windows Win+H vs Dragon: <a href="/en/blog/best-dictation-software-for-windows">best dictation software for Windows</a>. What “offline” actually means: <a href="/en/blog/offline-speech-to-text">offline speech to text</a>.</p>

<h2>Offline desktop dictation into Gmail with HyperWhisper</h2>

<p>OS dictation is enough for a short reply. It is a weak tool when you want custom vocabulary, a Whisper or Parakeet model, no silence timeout, the same shortcut in Gmail and every other app, or a Linux desktop without Talk to type.</p>

<p><a href="/en/download">HyperWhisper</a> is a native app (macOS 14.6+, Windows 10/11, Ubuntu 22.04+ or Debian 12+ amd64). Press the global hotkey (toggle, or push-to-talk if you enable it), speak, and the text is pasted at the cursor — Gmail in Chrome, Safari, Firefox, or Edge, and Apple Mail / Outlook if that is where you compose. After you download a local <a href="/docs/models">Whisper or Parakeet</a> model, audio stays on the device. Unlimited local transcription, no account. Email drafts never leave the computer for that transcription.</p>

<ol>
  <li>Install HyperWhisper from the <a href="/en/download">download page</a> and grant Microphone (and, on Mac, Accessibility / input monitoring as prompted). See <a href="/docs/permissions">permissions</a>.</li>
  <li>Download a local model in Model Library. Leave the mode on On Device. Turn cloud transcription and cloud post-processing off if the draft must stay local.</li>
  <li>Open Gmail, click Compose, click in the message body.</li>
  <li>Press the shortcut (default <kbd>⌥</kbd>+<kbd>Space</kbd> on Mac; <kbd>Ctrl</kbd>+<kbd>Alt</kbd> on Windows and Linux). Speak. Press it again to stop. The transcript is pasted at the cursor.</li>
  <li>On Linux Wayland, grant the <code>hyperwhisper-input</code> group so the global shortcut works; without it, you can still transcribe from the main window and paste. See <a href="/docs/linux-installation">Linux installation</a>.</li>
</ol>

<p>The Mail mode can add a greeting and sign-off if you turn post-processing on. That pass sends the <em>transcript</em> to the language-model provider you chose unless you use local Gemma on Apple Silicon. For a private draft, leave post-processing off.</p>

<p><a href="/en/download">Download HyperWhisper</a> — free local dictation for Gmail, Mail, Outlook, and every other text field.</p>

<h2>FAQ</h2>

<h3>How do I dictate in Gmail?</h3>
<p>Click in the compose body, then start a listener that types into the focused field: Apple Dictation, Windows <kbd>Win</kbd>+<kbd>H</kbd>, Chrome Talk to type, or a desktop app such as <a href="/en/download">HyperWhisper</a>. Gmail itself has no dictation button.</p>

<h3>Is there dictation for Gmail in the browser?</h3>
<p>Not as a Gmail feature. Chrome Talk to type works in Compose if you are signed into Chrome (not Incognito). Google Docs voice typing is a different product and does not run in Gmail. A system-wide app works in any browser, including Firefox and Safari.</p>

<h3>Are Gmail dictation extensions private?</h3>
<p>Only if you accept what they can read. An extension with access to <code>mail.google.com</code> can see more than the sentence you just spoke. Chrome Talk to type collects your voice recording, typed words, and page details. Local HyperWhisper models keep the recording on the device after you download them.</p>

<h3>Can I dictate in Gmail offline?</h3>
<p>Win+H is not a reliable offline path. Apple Dictation can be on-device for general text if Keyboard settings say so. HyperWhisper local models are offline after the model download. Chrome Talk to type needs a signed-in Chrome session and sends audio to Google.</p>
`;

export const dictateInGmail: BlogPost = {
  locale: "en",
  slug: "dictate-in-gmail",
  frontMatter: {
    title: "How to Dictate in Gmail on Mac, Windows & Linux ({{YEAR}})",
    description:
      "Dictate in Gmail on Mac, Windows, and Linux. OS dictation vs Gmail extensions vs offline desktop dictation. Email drafts stay on your computer.",
    date: "2026-12-23T14:00:00.000Z",
    tags: ["Gmail", "Dictation", "Privacy", "Email"],
    slug: "dictate-in-gmail",
  },
  content: "",
  html,
};

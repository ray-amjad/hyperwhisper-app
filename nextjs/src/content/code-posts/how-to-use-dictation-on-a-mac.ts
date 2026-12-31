import type { BlogPost } from "@/src/content/blog";

// Apple Dictation setup, shortcuts, punctuation/formatting commands, and the
// on-device vs Siri-servers note: Mac User Guide mh40584 and mh40695,
// re-read 2026-12-19. Path is System Settings → Keyboard → Dictation
// (Sonoma / Sequoia / current macOS). 30-second silence stop, Microphone key
// tap vs hold, Voice Control conflict, auto-punctuation, and “any length
// without a timeout” are from that guide. HyperWhisper facts:
// messages/en.json, docs/keyboard-shortcuts.mdx, docs/vocabulary.mdx,
// docs/transcription-modes.mdx, docs/models.mdx, docs/system-requirements.mdx.
// This page does not invent Apple offline-language lists or HyperWhisper
// accuracy percentages.
const html = `
<p><strong>Updated December 19, 2026.</strong> <strong>How to use dictation on a Mac:</strong> turn on Apple Dictation, pick a shortcut, put the cursor in a text field, and speak. That is how you <strong>voice type on a Mac</strong>, <strong>activate dictation on Mac</strong>, and <strong>dictate on Mac</strong> with the built-in feature. This page is the setup: System Settings → Keyboard → Dictation, shortcuts, punctuation commands, and what is actually offline on Apple Silicon. Apple Dictation is the right start. If you need custom vocabulary, a Whisper or Parakeet model, or LLM cleanup, <a href="/en/download">HyperWhisper</a> is the dedicated app — see also <a href="/en/blog/mac-voice-dictation-software">Mac voice dictation software</a>.</p>

<h2>Turn on Apple Dictation</h2>

<ol>
  <li>Choose Apple menu → System Settings, then click <strong>Keyboard</strong> in the sidebar (scroll if you need to).</li>
  <li>Go to <strong>Dictation</strong> and turn it on.</li>
  <li>Click <strong>Enable</strong>. If you are asked whether you want to improve Siri and Dictation, click <strong>Share Audio Recordings</strong> or <strong>Not Now</strong>. You can change that later in Privacy &amp; Security → Analytics &amp; Improvements.</li>
  <li>Open the <strong>Shortcut</strong> menu and pick how you start Dictation, or use the Microphone key if your keyboard has one.</li>
  <li>Place the insertion point in Mail, Notes, Pages, a browser, or any other text field. Start Dictation, wait for the pulsing cursor or the tone, and speak.</li>
  <li>Press Escape, the Microphone key, or the shortcut to stop. Dictation also stops after 30 seconds of silence. Apple says you can dictate text of any length without a timeout while you keep speaking.</li>
</ol>

<p>On a Mac with Apple silicon you can keep using the keyboard while you speak. The cursor stops highlighting while you type, then resumes so you can continue dictating. Full steps: Apple’s <a href="https://support.apple.com/guide/mac-help/use-dictation-mh40584/mac" rel="nofollow noopener" target="_blank">Dictate messages and documents on Mac</a>.</p>

<p>Dictation is not Voice Control. Voice Control is System Settings → Accessibility → Voice Control. While it is on, you use Voice Control to dictate; standard macOS Dictation is not available.</p>

<h2>Shortcuts</h2>

<p>Apple’s default is the Microphone key in the function-key row, if the keyboard has one. Press and release it to start Dictation; press and hold it to start Siri (Siri must be enabled). You can instead choose a shortcut under Keyboard → Dictation → Shortcut, including Customize (for example Option-Z). Apple notes that choosing a Dictation shortcut can automatically change “Press fn key to” or “Press Globe key to” in Keyboard settings. If Globe starts opening emoji, that is why — pick the shortcut again, or set Globe back.</p>

<p>You can always choose <strong>Edit → Start Dictation</strong> from the menu bar. If the menu works and the key does not, the engine is on and the shortcut is the bug. For “dictation not working,” see <a href="/en/blog/dictation-not-working-on-mac">dictation not working on Mac</a>.</p>

<h2>Punctuation and formatting commands</h2>

<p>In supported languages, Dictation inserts commas, periods, and question marks as you speak (Auto-punctuation under Keyboard → Dictation). You can still say the mark. Useful commands from Apple’s <a href="https://support.apple.com/guide/mac-help/commands-for-dictating-text-mh40695/mac" rel="nofollow noopener" target="_blank">commands for dictating text</a>:</p>

<table>
  <thead>
    <tr>
      <th>Say</th>
      <th>Result</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>period / full stop / point / dot</td>
      <td>.</td>
    </tr>
    <tr>
      <td>comma, question mark, exclamation mark</td>
      <td>, ? !</td>
    </tr>
    <tr>
      <td>new line</td>
      <td>Return once</td>
    </tr>
    <tr>
      <td>new paragraph</td>
      <td>Return twice</td>
    </tr>
    <tr>
      <td>quote / end quote</td>
      <td>“ ”</td>
    </tr>
    <tr>
      <td>open parenthesis / close parenthesis</td>
      <td>( )</td>
    </tr>
    <tr>
      <td>colon, semicolon, hyphen</td>
      <td>: ; -</td>
    </tr>
    <tr>
      <td>caps on / caps off</td>
      <td>Title Case on the next phrase, then back to default</td>
    </tr>
    <tr>
      <td>all caps / all caps on / all caps off</td>
      <td>ONE WORD or a phrase in ALL CAPS</td>
    </tr>
    <tr>
      <td>numeral / roman numeral</td>
      <td>Next phrase as a number or a Roman numeral</td>
    </tr>
    <tr>
      <td>no space on / no space off</td>
      <td>Run words together, then resume spacing</td>
    </tr>
    <tr>
      <td>heart emoji, car emoji, …</td>
      <td>The named emoji, in languages that support it</td>
    </tr>
  </tbody>
</table>

<p>Ambiguous words are underlined in blue. Click the underline to pick an alternative, or type over it.</p>

<h2>Offline vs online dictation on Apple Silicon</h2>

<p>Apple tells you to read the text under Dictation in Keyboard settings. On many Apple Silicon Macs, voice inputs and transcripts for <em>general text</em> Dictation (messages, notes — not a search box) are processed on the device and not sent to Siri servers. That is the offline path. It depends on the Mac, the OS, and the language pack.</p>

<p>Download languages under Keyboard → Dictation → Languages → Edit before you expect them to work without a network. A pack that is still downloading is not offline yet. Search fields can still go to Siri servers even when general text is on-device. If the sentence under Dictation says otherwise on your Mac, believe that sentence.</p>

<p>Intel Macs can still use Dictation; whether a given language is on-device is the same Keyboard-settings check, not a guarantee from this page.</p>

<h2>Honest limits of built-in Apple Dictation</h2>

<p>Apple Dictation is good at short prose in Mail and Notes. It is a weak tool when the words are not everyday English, or when you want the transcript cleaned up after the fact.</p>

<ul>
  <li><strong>Technical terms and names.</strong> Case captions, drug names, APIs, and client names come out as common words. There is no custom vocabulary list to teach it “certiorari” or your product names.</li>
  <li><strong>No custom vocabulary or prompts.</strong> You cannot attach a word list or a “format this as an email” instruction to Apple Dictation.</li>
  <li><strong>No LLM cleanup.</strong> What it heard is what you get, plus auto-punctuation in supported languages. There is no post-processing pass.</li>
  <li><strong>No Whisper or Parakeet models.</strong> You cannot pick an on-device engine. The recognizer is Apple’s.</li>
  <li><strong>Silence timeout.</strong> 30 seconds without speech ends the session, even if you were still composing the next sentence.</li>
  <li><strong>Mac only, in the OS.</strong> The same shortcut does not follow you to Windows or Linux.</li>
</ul>

<h2>How HyperWhisper upgrades Mac dictation</h2>

<p><a href="/en/download">HyperWhisper</a> is a native app for macOS 14.6+ (Apple Silicon or Intel). Press the global hotkey (default <kbd>⌥</kbd>+<kbd>Space</kbd>), speak, and the text is pasted where the cursor is — any app, not only Apple’s. After you download a local <a href="/docs/models">Whisper or Parakeet</a> model, audio stays on the Mac. Unlimited local transcription, no account.</p>

<p>Add names and jargon in <a href="/docs/vocabulary">custom vocabulary</a>. <a href="/docs/transcription-modes">Modes</a> can run optional AI post-processing (punctuation, email shape, a custom prompt) — local Gemma on Apple Silicon, or a cloud/BYOK LLM if you turn that on. File import is a different job: <a href="/en/blog/how-to-transcribe-audio-to-text">how to transcribe audio to text</a>.</p>

<p>That is the upgrade when Apple Dictation mangles terms, cannot take a prompt, or drops you after a pause. It is not Voice Control, and it is not a phone app. Mac-app roundup: <a href="/en/blog/mac-voice-dictation-software">best dictation app for Mac</a>.</p>

<p><a href="/en/download">Download HyperWhisper for Mac</a> — free for local dictation.</p>

<h2>FAQ</h2>

<h3>How do I activate dictation on a Mac?</h3>
<p>System Settings → Keyboard → Dictation → on → Enable. Pick a shortcut (or the Microphone key), click in a text field, start Dictation, and speak.</p>

<h3>How do I voice type on a Mac?</h3>
<p>That is Apple Dictation. Turn it on as above, then use the shortcut in any text field. For a dedicated app with a global hotkey and local models, install <a href="/en/download">HyperWhisper</a>.</p>

<h3>Does Apple Dictation work offline on Apple Silicon?</h3>
<p>Often, for general text, once the language pack is downloaded — if Keyboard settings say processing is on-device. Confirm the sentence under Dictation. Search boxes may still use Siri servers.</p>

<h3>Can Apple Dictation learn legal or technical terms?</h3>
<p>Not with a vocabulary list you control. Teach terms in a third-party app that has custom vocabulary, such as HyperWhisper, or pick them from the blue underline when Apple offers an alternative.</p>
`;

export const howToUseDictationOnAMac: BlogPost = {
  locale: "en",
  slug: "how-to-use-dictation-on-a-mac",
  frontMatter: {
    title: "How to Use Dictation on a Mac ({{YEAR}})",
    description:
      "How to use dictation on a Mac: turn it on, set the shortcut, voice type with punctuation. Apple Dictation limits vs HyperWhisper.",
    date: "2026-12-19T16:00:00.000Z",
    tags: ["Mac", "Dictation", "Apple Dictation", "How to"],
    slug: "how-to-use-dictation-on-a-mac",
  },
  content: "",
  html,
};

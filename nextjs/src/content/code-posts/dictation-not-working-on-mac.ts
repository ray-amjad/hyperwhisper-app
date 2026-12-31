import type { BlogPost } from "@/src/content/blog";

// Apple Dictation facts: Mac User Guide “Dictate messages and documents”
// (support.apple.com/guide/mac-help/use-dictation-mh40584/mac) and
// “Commands for dictating text” (mh40695), re-read 2026-12-19. Keyboard path
// is System Settings → Keyboard → Dictation on Sonoma 14 / Sequoia 15 and
// later. Voice Control conflict, Microphone key tap vs hold (Siri), 30-second
// silence stop, and on-device processing note are from that guide. Microphone
// source and language packs are in the same Keyboard pane. corespeechd is a
// community restart of the per-user speech daemon (KeepAlive launch agent);
// Apple does not document killall. SpeechRecognitionCore XPC services start
// on demand. Network: Apple’s on-device vs Siri-server sentence under
// Dictation in Keyboard settings — confirm on the Mac; search boxes can still
// go to Siri servers. HyperWhisper facts: messages/en.json, docs/permissions.mdx,
// docs/keyboard-shortcuts.mdx, docs/models.mdx, docs/vocabulary.mdx,
// docs/system-requirements.mdx. Duplicate Outrank slug dictation-mac-not-working
// already 308s here (config/redirects.mjs, REDIRECTED_BLOG_SLUGS). This page
// does not invent success rates or claim killall is an official fix.
const html = `
<p><strong>Updated December 27, 2026.</strong> <strong>Dictation not working on Mac</strong> is almost always a settings problem, not a broken keyboard. Work this checklist in System Settings → Keyboard → Dictation (Sonoma, Sequoia, and current macOS), then the sections below: microphone, shortcut, language pack, network for Apple server dictation, and restarting the speech process. If Apple Dictation still cuts out after a pause, needs the internet for your language, or never learns your names, <a href="/en/download">HyperWhisper</a> is offline, on-device Mac dictation with a global hotkey — free to download, no account.</p>

<p><a href="/en/download">Download HyperWhisper for Mac</a> — local Whisper and Parakeet models, unlimited on-device transcription.</p>

<h2>Quick checklist</h2>

<ol>
  <li><strong>Toggle Dictation.</strong> System Settings → Keyboard → Dictation: turn it off, wait a few seconds, turn it on, click Enable if asked.</li>
  <li><strong>Microphone source.</strong> In the same Dictation section, set Microphone source to the built-in mic (not Automatic, AirPods, or a display with no mic). Confirm the input meter moves in System Settings → Sound → Input.</li>
  <li><strong>Voice Control off.</strong> System Settings → Accessibility → Voice Control. When Voice Control is on, Apple’s guide is explicit: you dictate with Voice Control; standard macOS Dictation is not available.</li>
  <li><strong>Shortcut / Fn / Globe.</strong> Check the Dictation Shortcut menu. Choosing a shortcut can change “Press fn key to” (or the Globe key) in Keyboard settings, so the key you remember may now open emoji or Siri.</li>
  <li><strong>Language pack.</strong> Dictation → Languages → Edit. Select the language you speak and wait for it to finish downloading.</li>
  <li><strong>Network, if Keyboard settings say so.</strong> Read the sentence under Dictation on <em>your</em> Mac. If voice inputs go to Siri servers for that language, a flaky Wi-Fi looks like “dictation not working.”</li>
  <li><strong>Restart the speech service.</strong> If it worked yesterday and died after sleep, run <code>killall corespeechd</code> in Terminal (details below).</li>
</ol>

<table>
  <thead>
    <tr>
      <th>What you see</th>
      <th>Likely cause</th>
      <th>Fix</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Nothing happens on the shortcut</td>
      <td>Shortcut changed, Fn/Globe remapped, or Voice Control on</td>
      <td>Keyboard → Dictation Shortcut; Accessibility → Voice Control; try Edit → Start Dictation</td>
    </tr>
    <tr>
      <td>Siri opens instead of Dictation</td>
      <td>Microphone key held instead of tapped</td>
      <td>Press and release the Microphone key; holding it starts Siri</td>
    </tr>
    <tr>
      <td>Mic icon, no text</td>
      <td>Wrong input device, low level, or stuck speech daemon</td>
      <td>Microphone source, Sound → Input, then <code>killall corespeechd</code></td>
    </tr>
    <tr>
      <td>Dictation greyed out</td>
      <td>Screen Time or a configuration profile</td>
      <td>Screen Time content restrictions, or your MDM profile — Keyboard settings will not override it</td>
    </tr>
    <tr>
      <td>Cuts out after a pause</td>
      <td>Apple stops Dictation after 30 seconds of silence</td>
      <td>Keep speaking, or use an app that does not time out on a pause</td>
    </tr>
    <tr>
      <td>Works on Wi-Fi, fails on a bad network</td>
      <td>That language is processed on Siri servers, not on-device</td>
      <td>Read the sentence under Dictation; finish the language download; or use a local app</td>
    </tr>
  </tbody>
</table>

<h2>Microphone input and permissions</h2>

<p>Dictation listens to the device named under Keyboard → Dictation → Microphone source. Apple’s Automatic option picks the device it thinks you will use. That guess is often AirPods that are still connected, a USB dock, or a studio display with no microphone. Set the built-in microphone while you test.</p>

<p>Then open System Settings → Sound → Input, speak, and watch the level. If the meter barely moves, raise input volume, uncover the MacBook mic array, or unplug the accessory that stole the default. Bluetooth headsets also add a delay while they switch into headset mode — the first word of a dictation can vanish.</p>

<p>Apple Dictation is a system feature, so it does not need an app listed under Privacy &amp; Security → Microphone. Third-party dictation apps do. If you install HyperWhisper later, grant Microphone there, or recording fails immediately. See <a href="/docs/permissions">macOS permissions</a>.</p>

<h2>Fn, Globe, and shortcut conflicts</h2>

<p>Start Dictation with the Microphone key (if your keyboard has one), the shortcut you chose, or Edit → Start Dictation. Apple: press and <em>release</em> the Microphone key to start Dictation; press and <em>hold</em> it to activate Siri. If Siri keeps appearing, you are holding the key.</p>

<p>The Dictation Shortcut menu can rewrite “Press fn key to” / “Press Globe key to” in the same Keyboard pane. If you pick “Press Fn (Function) Key Twice,” that option becomes Start Dictation (Press Fn Twice). If Globe is set to Show Emoji &amp; Symbols, Globe opens the emoji picker, not Dictation. Keyboard remappers (Karabiner and similar) can intercept the key before macOS sees it.</p>

<p>A clean test: open TextEdit and choose <strong>Edit → Start Dictation</strong>. If that types and the shortcut does not, Dictation itself is fine — fix the key, not the speech engine.</p>

<h2>Toggle Dictation and download language packs</h2>

<p>Turn Dictation off, wait a few seconds, turn it on, click Enable. If macOS asks whether you want to improve Siri and Dictation, you can share audio recordings or skip (Not Now). You can change that later in Privacy &amp; Security → Analytics &amp; Improvements → Improve Siri &amp; Dictation.</p>

<p>For another language: Keyboard → Dictation → Languages → Edit, then select the language and region. macOS downloads the pack. Several languages can be enabled; only one is live while you speak. Speaking Dutch while English is selected produces English-shaped nonsense, not a language switch. With more than one language enabled, click the language abbreviation next to the cursor (or press Globe, if that key is free) to switch.</p>

<p>A language that has not finished downloading will not be reliably offline, and it will not be a reliable online pass either. Wait until the download finishes before you decide Dictation is broken.</p>

<h2>Network and Apple server dictation</h2>

<p>On Apple Silicon, Apple documents that many setups process general-text Dictation on the device rather than sending it to Siri servers. That is not a blog-post rule — it is the sentence under Dictation in Keyboard settings on <em>your</em> Mac. Read it.</p>

<p>If that sentence says voice inputs are processed on the device, a dead network should not stop general-text Dictation (search boxes can still go to Siri servers). If it says they are sent to Apple, then “dictation on Mac not working” on a plane, a captive portal, or a flaky guest Wi-Fi is the server path failing, not a broken microphone. Finish the language pack, try a network you trust, or use an app whose models stay on the Mac after download.</p>

<p>Apple’s own steps: <a href="https://support.apple.com/guide/mac-help/use-dictation-mh40584/mac" rel="nofollow noopener" target="_blank">Dictate messages and documents on Mac</a>. First-time setup (shortcuts, punctuation, offline vs online) is in <a href="/en/blog/how-to-use-dictation-on-a-mac">how to use dictation on a Mac</a>.</p>

<h2>Reset corespeechd / SpeechRecognitionCore</h2>

<p>If Dictation worked, then stopped after sleep or a long idle, restart the speech service. In Terminal:</p>

<pre><code>killall corespeechd</code></pre>

<p>macOS relaunches <code>corespeechd</code> on its own (the launch agent is KeepAlive). You should not need <code>sudo</code> or <code>killall -9</code> for the per-user instance. Apple does not document this command; it is a restart of the daemon that owns on-device speech, not a repair of a disabled toggle, Voice Control lockout, a missing language pack, or a server-side language.</p>

<p>Older guides also <code>killall</code> <code>DictationIM</code>, <code>com.apple.SpeechRecognitionCore.speechrecognitiond</code>, and <code>com.apple.SpeechRecognitionCore.brokerd</code>. Those SpeechRecognitionCore processes start on demand. While Dictation is idle they are often not running, so killall prints “No matching processes belonging to you were found” and does nothing useful. Run them only if you can see them in Activity Monitor during an active dictation.</p>

<p>If the control is greyed out with a Screen Time or profile note, none of this helps — lift the restriction first.</p>

<h2>When you are tired of Apple Dictation cutting out</h2>

<p>Two limits are by design. Dictation stops after 30 seconds of silence. And if Keyboard settings show that your language is not processed on-device, a flaky network looks like “dictation on Mac not working.” There is also no custom vocabulary, no choice of Whisper or Parakeet model, and no prompt to clean up what you said.</p>

<p><a href="/en/download">HyperWhisper</a> is a native Mac app (macOS 14.6+) that records on a global hotkey (default <kbd>⌥</kbd>+<kbd>Space</kbd>) and pastes into any app where you can type. Local Whisper and Parakeet models stay on the Mac after you download them — no account, unlimited local transcription, audio does not leave the device. That is the usual fix when built-in Dictation needs the internet or drops the last sentence of a thought. Model list: <a href="/docs/models">models</a>. Add names in <a href="/docs/vocabulary">custom vocabulary</a>.</p>

<p>It is not a replacement for Voice Control (hands-free clicks) or for Apple’s emoji-and-punctuation command list. It is dictation that keeps going when you pause, with models you pick. Comparison of Mac apps: <a href="/en/blog/mac-voice-dictation-software">best dictation app for Mac</a>. Broader round-up: <a href="/en/blog/best-dictation-software">best dictation software</a>.</p>

<p><a href="/en/download">Download HyperWhisper for Mac</a> — free for local, offline dictation.</p>

<h2>FAQ</h2>

<h3>Why is dictation not working on my Mac?</h3>
<p>Work the checklist: toggle Dictation, set the microphone source, turn Voice Control off, confirm the Fn/Globe shortcut, finish the language download, check whether that language needs Siri servers, then <code>killall corespeechd</code> if it died after sleep. Edit → Start Dictation tells you whether the engine or the key is at fault.</p>

<h3>Why does dictation on Mac keep cutting out?</h3>
<p>Apple stops Dictation after 30 seconds of silence. A wrong mic, a Bluetooth headset waking up, an on-device language that never finished downloading, or a server-side language on a bad network also looks like a cut-out. If you need to pause while you think, use an app that does not apply that timeout.</p>

<h3>Does Mac dictation work offline?</h3>
<p>Often, on Apple Silicon, for general text — if Keyboard settings say voice inputs are processed on the device and the language pack is downloaded. Confirm the sentence under Dictation on your Mac. HyperWhisper local models are offline after the model download.</p>

<h3>Is there a free offline dictation app for Mac?</h3>
<p>Yes. <a href="/en/download">HyperWhisper</a> is free and open source, with unlimited on-device Whisper and Parakeet transcription and no account. Apple Dictation is also free and can be on-device depending on your Mac and settings.</p>
`;

export const dictationNotWorkingOnMac: BlogPost = {
  locale: "en",
  slug: "dictation-not-working-on-mac",
  frontMatter: {
    title: "Dictation Not Working on Mac? Checklist ({{YEAR}})",
    description:
      "Dictation not working on Mac? Mic, shortcut, language, network, then corespeechd. Offline Mac dictation that does not cut out.",
    date: "2026-12-19T18:00:00.000Z",
    updated: "2026-12-27T18:00:00.000Z",
    tags: ["Mac", "Dictation", "Apple Dictation", "Troubleshooting"],
    slug: "dictation-not-working-on-mac",
  },
  content: "",
  html,
};

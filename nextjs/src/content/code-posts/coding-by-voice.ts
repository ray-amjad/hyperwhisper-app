import type { BlogPost } from "@/src/content/blog";

// 2026 voice-coding is NL prompts into AI coding tools, not Talon-style
// character dictation. HyperWhisper pastes at the cursor (any app, including
// terminals and editors). Code preset: transcription-modes.mdx (spoken
// symbols → syntax when post-processing is on). Vocabulary replacements
// explicitly include C++, C#, .NET (vocabulary.mdx). Local models:
// docs/models.mdx. Linux: /en/linux, linux-installation.mdx (Wayland
// hyperwhisper-input). Shortcuts: keyboard-shortcuts.mdx (toggle vs
// push-to-talk). Platforms: system-requirements.mdx. HyperWhisper does not
// generate code, join a language server, or ship Talon. Do not invent
// editor plugins or WER scores.
const html = `
<p><strong>Updated December 25, 2026.</strong> <strong>Coding by voice</strong> in {{YEAR}} is not spelling out syntax character by character. Developers who search <strong>voice coding</strong>, <strong>speech to code</strong>, <strong>voice to code</strong>, and “how developers work by voice” are almost always doing the same job: speaking a natural-language prompt, a spec, a PR review, a commit message, or a paragraph of docs into the tool that already writes the code — Claude Code, Cursor, VS Code, or a terminal agent. <a href="/en/download">HyperWhisper</a> is the system-wide dictation layer: a global shortcut that pastes into whichever field is focused, with local models so proprietary code and prompts stay on the device. It does not compile, refactor, or talk to your language server.</p>

<p><a href="/en/download">Download HyperWhisper</a> — free for Mac, Windows, and Linux. Local models, no account, unlimited on-device transcription.</p>

<h2>How developers actually code by voice today</h2>

<p>Two eras get conflated:</p>

<table>
  <thead>
    <tr>
      <th>Workflow</th>
      <th>What you speak</th>
      <th>What you need</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Natural-language prompts (2026 default)</td>
      <td>“Add a retry around this fetch, exponential backoff, don’t change the public API.” Specs, review comments, commit messages, README sections</td>
      <td>A global dictation hotkey into Cursor, Claude Code, VS Code Copilot Chat, a terminal, or a browser box. Custom names. Optionally a cleanup pass</td>
    </tr>
    <tr>
      <td>Spoken syntax (still useful, narrower)</td>
      <td>“open paren,” “fat arrow,” “camel case user name”</td>
      <td>A code-oriented mode that maps those phrases to <code>(</code>, <code>=&gt;</code>, <code>userName</code>. HyperWhisper’s <strong>Code</strong> preset does this when post-processing is on. Hands-free editors such as Talon are a different product</td>
    </tr>
  </tbody>
</table>

<p>The first workflow is how most developers work by voice now: the coding model holds the syntax; your voice holds the intent. HyperWhisper fills the prompt box. It does not replace Cursor or Claude Code.</p>

<h2>Global push-to-talk into the editor and the terminal</h2>

<p>Click in the chat, the commit box, the README, or the shell. Press the shortcut. Speak. The transcript is pasted at the cursor — VS Code, Cursor, JetBrains, a browser IDE, iTerm, Windows Terminal, GNOME Terminal.</p>

<ul>
  <li><strong>Toggle</strong> (default) — press once to start, again to stop. Hands free while you think.</li>
  <li><strong>Push-to-talk</strong> — hold to record, release to stop. Better for short prompts. On Linux, push-to-talk starts <strong>Disabled</strong>; turn it on in Shortcuts if you want it.</li>
  <li><strong>Double-press to lock</strong> — tap the push-to-talk key twice to lock recording on.</li>
</ul>

<p>Defaults: <kbd>⌥</kbd>+<kbd>Space</kbd> on Mac; <kbd>Ctrl</kbd>+<kbd>Alt</kbd> on Windows and Linux. Change them in Shortcuts settings. On Linux Wayland, grant the <code>hyperwhisper-input</code> group so the global shortcut works; without it, you can still transcribe from the main window and paste. X11 sessions that report <code>XDG_SESSION_TYPE=x11</code> do not need the group for shortcuts. Install notes: <a href="/en/linux">HyperWhisper on Linux</a> and <a href="/docs/linux-installation">Linux installation</a>.</p>

<h2>Custom vocabulary for repo, API, and framework names</h2>

<p>Prompt dictation fails on the words that matter in <em>your</em> tree: package names, internal APIs, coworkers’ handles, <code>C#</code>, <code>.NET</code>, <code>C++</code>. Built-in OS dictation will not learn them. Add them in <a href="/docs/vocabulary">custom vocabulary</a> as hints (bias the recognizer) or as replacements (rewrite after the fact). Replacements are word-boundary and case-insensitive; the docs use <code>C++</code>, <code>C#</code>, and <code>.NET</code> as examples that still match as whole tokens.</p>

<p>Paste a list, one term per line, if you are seeding a repo glossary. Entries stay on the device. They apply to the raw transcript and to any cleanup pass.</p>

<h2>Post-processing modes for prompts vs spoken syntax</h2>

<p>Each <a href="/docs/transcription-modes">mode</a> stores one engine and one cleanup preset. For prompt dictation, start with <strong>Hyper</strong> (punctuation, light grammar, your words) or <strong>Note</strong> for a spec with headings. Turn post-processing <strong>Off</strong> when you want the raw words — “new line” / “new paragraph” still insert a break.</p>

<p>The <strong>Code</strong> preset is the spoken-syntax path: “open paren” becomes <code>(</code>, “fat arrow” becomes <code>=&gt;</code>, “camel case user name” becomes <code>userName</code>. No automatic capitalization or punctuation. Use it when you are actually dictating code. Do not use it for a paragraph you are about to send to Claude Code — you want sentences, not symbols.</p>

<p>Cloud post-processing sends the <em>transcript</em> to the language-model provider you chose. For proprietary prompts, leave it off, or use local <strong>Gemma 4</strong> cleanup on-device (Apple Silicon on Mac; Windows and Linux via the local LLM runtime). Screen Text, if you enable it on a mode, adds recognized on-screen text to that request; the screenshot stays on the device. That can help a cleanup pass see the function under the cursor. It is optional.</p>

<h2>Local offline models so code and prompts stay on-device</h2>

<p>A cloud dictation app that hears “here’s the auth middleware” has heard your auth middleware. After you download a local model, HyperWhisper transcribes on the machine. No speech vendor receives that audio for that job. Cloud and BYOK paths send audio off-device — leave them off for proprietary work.</p>

<p>Practical local picks from the <a href="/docs/models">model library</a>:</p>

<ul>
  <li><strong>Parakeet V2</strong> — fastest accurate on-device English. Everyday prompt dictation.</li>
  <li><strong>Whisper Small</strong> — usual balance, 101 languages. <strong>Large v3</strong> if you want the highest on-device Whisper checkpoint and the machine can hold 3.1 GB.</li>
  <li><strong>Nemotron 3.5</strong> / <strong>Qwen3 ASR</strong> — extra multilingual options; language lists differ by platform.</li>
  <li><strong>Apple Speech</strong> — Mac-only, no download, fastest private start.</li>
</ul>

<p>macOS 14.6+, Windows 10/11 (x64 and ARM64), Linux Ubuntu 22.04+ or Debian 12+ amd64. 8 GB of RAM is recommended. Unlimited local transcription, no account. Optional HyperWhisper Cloud credits start at $5 if a noisy call recording may leave the machine. There is no HyperWhisper subscription.</p>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux. Put the cursor in Cursor, Claude Code, VS Code, or the terminal, press the shortcut, and speak the prompt — not the brackets.</p>

<h2>FAQ</h2>

<h3>What is coding by voice in {{YEAR}}?</h3>
<p>Mostly dictating intent into an AI coding tool: prompts, specs, reviews, commit messages, docs. Character-by-character voice coding still exists (Talon, HyperWhisper’s Code preset) but it is not how most developers work by voice day to day.</p>

<h3>Is voice coding the same as speech to code?</h3>
<p>Searchers use <strong>voice coding</strong>, <strong>speech to code</strong>, and <strong>voice to code</strong> interchangeably. In HyperWhisper it means speech-to-text into the editor or agent you already use. The coding model writes the code. HyperWhisper does not.</p>

<h3>Can I keep proprietary code off the cloud while dictating?</h3>
<p>For the speech step, yes: download a local model and leave HyperWhisper Cloud and cloud post-processing off. The coding tool you paste into (Cursor, Claude Code, a hosted Copilot) is a separate question — that product’s privacy policy still applies to the prompt you just pasted.</p>

<h3>Does HyperWhisper run on Linux for voice coding?</h3>
<p>Yes. Ubuntu 22.04+ or Debian 12+ on amd64. Global shortcuts on Wayland need the <code>hyperwhisper-input</code> group. Details: <a href="/en/linux">Linux</a>.</p>
`;

export const codingByVoice: BlogPost = {
  locale: "en",
  slug: "coding-by-voice",
  frontMatter: {
    title: "Coding by Voice: Dictate Prompts ({{YEAR}})",
    description:
      "Coding by voice in {{YEAR}}: dictate prompts, specs, and reviews into Cursor, Claude Code, and VS Code. Local models keep proprietary code on-device.",
    date: "2026-12-25T14:00:00.000Z",
    tags: ["Coding", "Dictation", "Developers", "Privacy"],
    slug: "coding-by-voice",
  },
  content: "",
  html,
};

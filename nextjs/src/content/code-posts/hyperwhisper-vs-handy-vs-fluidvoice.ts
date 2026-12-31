import type { BlogPost } from "@/src/content/blog";

// Handy facts: https://handy.computer and cjpais/Handy (README.md, LICENSE,
// src-tauri/src/settings.rs, v0.10.2 release assets), read 2026-12-01.
// FluidVoice facts: https://fluidvoice.com FAQ / platform section and
// altic-dev/FluidVoice README.md (Get FluidVoice table, license, models),
// read the same day. Windows and Linux download pages returned HTTP 500 on
// that date, so this post does not invent installer formats or CPU
// architectures for those betas. HyperWhisper facts: LICENSE (Apache-2.0),
// nextjs/src/content/docs/system-requirements.mdx, voice-coding.mdx,
// shared-prompts. Re-read all three before editing a claim.
const html = `
<p><strong>Updated December 1, 2026.</strong> <strong>FluidVoice for Windows</strong> and <strong>FluidVoice for Linux</strong> both exist, but they are betas. FluidVoice’s own site says Mac is available now, Windows is in beta, and Linux is in early beta. <strong>Handy</strong> already ships released apps for Windows, macOS, and Linux. <a href="/en/download">HyperWhisper</a> also ships released apps for Windows, Mac, and Linux. This page is the <strong>FluidVoice vs Handy</strong> comparison, with HyperWhisper as the third released option, citing each project’s website and GitHub repository.</p>

<p><em>Handy facts are from <a href="https://handy.computer" rel="nofollow noopener" target="_blank">handy.computer</a> and <a href="https://github.com/cjpais/Handy" rel="nofollow noopener" target="_blank">github.com/cjpais/Handy</a> (README, MIT license, settings defaults, and the v0.10.2 release). FluidVoice facts are from <a href="https://fluidvoice.com" rel="nofollow noopener" target="_blank">fluidvoice.com</a> and <a href="https://github.com/altic-dev/FluidVoice" rel="nofollow noopener" target="_blank">github.com/altic-dev/FluidVoice</a>, as published on December 1, 2026. Apps change quickly; check their pages before you choose.</em></p>

<h2>Handy vs FluidVoice</h2>

<p>People searching <strong>FluidVoice vs Handy</strong> (or “fluid voice vs handy”) are usually asking which of the two free, local dictation apps to install, and whether FluidVoice has caught up on Windows or Linux. Side by side:</p>

<table>
  <thead>
    <tr>
      <th></th>
      <th>Handy</th>
      <th>FluidVoice</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Windows</td>
      <td>Released. v0.10.2 ships x64 and ARM64 installers (<code>.exe</code> and <code>.msi</code>)</td>
      <td>Beta. Features and models vary by device</td>
    </tr>
    <tr>
      <td>Linux</td>
      <td>Released. v0.10.2 ships amd64 and aarch64 packages (<code>.deb</code>, <code>.rpm</code>, AppImage)</td>
      <td>Early beta. Features and models vary by device</td>
    </tr>
    <tr>
      <td>macOS</td>
      <td>Released</td>
      <td>Available now, macOS 15 or later</td>
    </tr>
    <tr>
      <td>Phone</td>
      <td>Not listed on handy.computer or the Handy README</td>
      <td>iPhone via TestFlight beta; Android waitlist</td>
    </tr>
    <tr>
      <td>Price</td>
      <td>Free</td>
      <td>Personal dictation free, no subscription. Enterprise is a separate sales path; optional cloud providers may charge</td>
    </tr>
    <tr>
      <td>License / source</td>
      <td>MIT. Open-source Tauri (Rust) desktop app</td>
      <td>GPLv3 macOS app (Apache-2.0 before 2026-02-23). The public repo is the Mac app. Fluid Intelligence is a privately maintained runtime, not in that source build</td>
    </tr>
    <tr>
      <td>Local speech models</td>
      <td>Whisper (Small, Medium, Turbo, Large) with GPU acceleration when available; Parakeet V3 on CPU</td>
      <td>On Mac: Fluid Speech Pro, Mini, and Pico; Parakeet; Whisper; Nemotron; Qwen3 ASR; Cohere Transcribe; Apple Speech. Intel Macs use Whisper; Fluid Speech and local Fluid Intelligence need Apple Silicon</td>
    </tr>
    <tr>
      <td>Text cleanup</td>
      <td>Filler-word removal on by default; optional LLM post-processing (off by default) with your own prompts</td>
      <td>On-device Fluid Intelligence (Ripple / Splash research previews on Mac) plus optional cloud providers and per-app cleanup styles</td>
    </tr>
    <tr>
      <td>Dedicated code mode</td>
      <td>None documented</td>
      <td>None documented</td>
    </tr>
  </tbody>
</table>

<h2>Is FluidVoice available on Windows or Linux?</h2>

<p><strong>Windows:</strong> yes, as a beta. FluidVoice’s FAQ on fluidvoice.com (read December 1, 2026) says “Mac is available now. Windows is in beta.” The README’s install table points Windows users at a Windows beta download. This page does not treat that beta as a finished Windows app, and it does not guess CPU architectures or installer types for it.</p>

<p><strong>Linux:</strong> yes, as an early beta. The same FAQ says “Linux is in early beta.” The README table labels Linux “Early beta.” Features and available models “vary by platform”; the README’s model list describes the Mac app.</p>

<p>If you need a <strong>released</strong> FluidVoice-class dictation app on Windows or Linux today, Handy and HyperWhisper are the two in this comparison that already publish non-beta desktop builds for those operating systems.</p>

<h2>HyperWhisper vs Handy vs FluidVoice at a glance</h2>

<table>
  <thead>
    <tr>
      <th></th>
      <th>HyperWhisper</th>
      <th>Handy</th>
      <th>FluidVoice</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>Platforms</td>
      <td>macOS 14.6+, Windows 10/11 (x64 and ARM64), Linux (Ubuntu 22.04+ or Debian 12+ on amd64)</td>
      <td>macOS, Windows, Linux</td>
      <td>macOS 15+; Windows beta; Linux early beta; iPhone TestFlight</td>
    </tr>
    <tr>
      <td>Windows</td>
      <td>Released native .NET (WPF) app, x64 and ARM64</td>
      <td>Released Tauri app, x64 and ARM64 installers</td>
      <td>Beta</td>
    </tr>
    <tr>
      <td>Linux</td>
      <td>Released .deb; Linux v1 is amd64 only</td>
      <td>Released; amd64 and aarch64 packages</td>
      <td>Early beta</td>
    </tr>
    <tr>
      <td>Price</td>
      <td>App and local transcription free; optional pay-as-you-go cloud credits</td>
      <td>Free</td>
      <td>Personal dictation free, no subscription</td>
    </tr>
    <tr>
      <td>License</td>
      <td>Apache-2.0, including the cloud backend</td>
      <td>MIT</td>
      <td>GPLv3 Mac app; Fluid Intelligence maintained privately</td>
    </tr>
  </tbody>
</table>

<h2>Windows and Linux in more detail</h2>

<ul>
  <li><strong>HyperWhisper</strong> is a native Windows app on .NET / WPF for Windows 10 and 11, with separate x64 and ARM64 installers. Local Whisper on ARM64 runs on the CPU and needs Windows 11+ (not Windows 10 ARM64). Parakeet on ARM64 is CPU-only. Linux v1 is a .deb for Ubuntu 22.04+ or Debian 12+ on amd64; ARM64 Linux is not in that matrix. After you download a local model, dictation works offline. Details: <a href="/docs/system-requirements">system requirements</a>.</li>
  <li><strong>Handy</strong> is a Tauri (Rust) app. Its README says it works on Windows, macOS, and Linux. The v0.10.2 GitHub release includes Windows <code>x64-setup.exe</code>, <code>arm64-setup.exe</code>, and matching <code>.msi</code> files, plus Linux amd64/aarch64 <code>.deb</code>, <code>.rpm</code>, and AppImage builds. Whisper uses GPU acceleration when available; Parakeet V3 is documented as CPU-optimized. On Windows it tells the Vulkan loader to skip implicit layers “to avoid crashes caused by overlay and capture hooks.”</li>
  <li><strong>FluidVoice</strong> is a macOS app first (macOS 15+, Swift / Xcode in the public repo). Windows is in beta and Linux is in early beta, per fluidvoice.com and the README. The public GitHub repository is the macOS app.</li>
</ul>

<h2>Cleaning up dictated code</h2>

<p>Raw speech-to-text writes “open paren” where you meant <code>(</code> and “use effect” where you meant <code>useEffect</code>. Handy and FluidVoice do not document a dedicated code mode. HyperWhisper does.</p>

<ul>
  <li><strong>HyperWhisper</strong> has a <strong>Code</strong> preset (documented in <a href="/docs/voice-coding">voice coding</a>; the prompt lives in the open-source <a href="https://github.com/ray-amjad/hyperwhisper-app/tree/main/shared-prompts" target="_blank" rel="noopener">shared-prompts</a> folder). It turns spoken symbols into syntax (“open paren”, “fat arrow”), applies case formatting when you ask for it (“camel case”), and can use Screen Text so on-screen identifiers keep their spelling. Code mode needs AI post-processing (HyperWhisper Cloud, your own API key, or a local LLM). Plain dictation with a local speech model does not.</li>
  <li><strong>Handy</strong> removes filler words by default (the list is editable). Optional LLM post-processing is off by default. Built-in providers in its settings include OpenAI, Anthropic, Groq, OpenRouter, Cerebras, Z.AI, and, on macOS ARM64, Apple Intelligence. It documents no mode for code.</li>
  <li><strong>FluidVoice</strong> offers Fluid Intelligence for on-device formatting and capitalization, plus optional cloud providers and per-app cleanup styles. It has Command Mode and Edit Mode (beta). It documents no mode for code.</li>
</ul>

<h2>Which should you pick?</h2>

<ul>
  <li><strong>You searched “FluidVoice Windows” or “FluidVoice Linux”:</strong> FluidVoice’s own pages call those betas (Linux: early beta). Handy and HyperWhisper already ship released Windows and Linux apps. HyperWhisper’s Linux build is amd64 only; Handy also publishes aarch64 Linux packages.</li>
  <li><strong>FluidVoice vs Handy, and you only use a Mac on macOS 15+:</strong> both are free local dictation apps. FluidVoice is built around the Mac app, Fluid Speech models, and on-device Fluid Intelligence. Handy is the simpler MIT-licensed tool: transcribe, paste, optional LLM cleanup off by default.</li>
  <li><strong>You dictate code:</strong> HyperWhisper is the only one of the three with a documented Code preset for symbols, casing, and on-screen identifiers.</li>
  <li><strong>You want the same released app on Windows, Mac, and Linux:</strong> Handy or <a href="/en/download">HyperWhisper</a>.</li>
</ul>

<p><a href="/en/download">Download HyperWhisper</a> for free on macOS, Windows, or Linux and try it alongside Handy or FluidVoice. Related: <a href="/en/blog/best-dictation-software-for-windows">Windows dictation vs Dragon</a>, <a href="/en/blog/free-speech-to-text-software">free speech to text software</a>.</p>

<h2>FAQ</h2>

<h3>Is FluidVoice available on Windows?</h3>
<p>Yes, as a <strong>beta</strong>. FluidVoice’s website FAQ (December 1, 2026) says Windows is in beta. Handy and HyperWhisper both ship released Windows apps (x64 and ARM64).</p>

<h3>Is FluidVoice available on Linux?</h3>
<p>Yes, as an <strong>early beta</strong>. The same FAQ and the FluidVoice README label Linux that way. Handy ships released Linux packages (amd64 and aarch64). HyperWhisper ships a released Linux .deb for Ubuntu 22.04+ / Debian 12+ on amd64.</p>

<h3>FluidVoice vs Handy: which should I use?</h3>
<p>If you need Windows or Linux today and want a non-beta installer, Handy is ahead of FluidVoice. If you are on macOS 15+ and want FluidVoice’s Mac-first models and on-device cleanup, FluidVoice is built for that. Neither documents a code-dictation mode; HyperWhisper does.</p>

<h3>Does HyperWhisper run on Windows, Mac, and Linux?</h3>
<p>Yes. HyperWhisper is a released desktop app on macOS 14.6+, Windows 10/11, and Linux (Ubuntu 22.04+ or Debian 12+ on amd64). Local models stay on the device. Download it from the <a href="/en/download">download page</a>.</p>
`;

export const hyperwhisperVsHandyVsFluidvoice: BlogPost = {
  locale: "en",
  slug: "hyperwhisper-vs-handy-vs-fluidvoice",
  frontMatter: {
    title: "FluidVoice vs Handy vs HyperWhisper ({{YEAR}})",
    description:
      "Does FluidVoice run on Windows or Linux? Compare FluidVoice vs Handy. HyperWhisper ships on Windows, Mac, and Linux.",
    date: "2026-12-01T15:00:00.000Z",
    tags: ["Comparison", "Handy", "FluidVoice", "Windows"],
    slug: "hyperwhisper-vs-handy-vs-fluidvoice",
  },
  content: "",
  html,
};

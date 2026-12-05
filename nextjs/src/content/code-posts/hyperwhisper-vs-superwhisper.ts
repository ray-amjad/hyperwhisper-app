import type { BlogPost } from "@/src/content/blog";

// Superwhisper facts, read 2026-12-05 from:
// https://superwhisper.com/docs/billing/plans
// https://superwhisper.com/docs/get-started/introduction
// https://superwhisper.com/linux
// https://superwhisper.com/download
// https://superwhisper.com/refund
// HyperWhisper facts: /docs/system-requirements, /docs/linux-installation,
// /docs/models, /docs/api-keys, /docs/cloud-credits, /docs/data-privacy,
// /docs/going-open-source, messages/en.json faq.questions.*, LICENSE.
// Do not invent ratings, user counts, or a paid HyperWhisper app tier.
const html = `
<p><strong>Updated December 5, 2026.</strong> Looking for a <strong>Superwhisper alternative</strong> on <strong>Windows</strong>, Mac, or Linux? Superwhisper and HyperWhisper both ship desktop dictation apps on all three, with a free local tier. Superwhisper also ships iOS and Android apps, plus a Linux build for Wayland. HyperWhisper is free and open source: local models and bring-your-own-key stay free, with optional pay-as-you-go Cloud credits. This page is the Superwhisper vs HyperWhisper comparison so a “superwhisper” or “superwhisper for Windows” search can land on a sourced side-by-side.</p>

<p><em>Superwhisper plans are from <a href="https://superwhisper.com/docs/billing/plans" rel="nofollow noopener" target="_blank">superwhisper.com/docs/billing/plans</a>, Linux details from <a href="https://superwhisper.com/linux" rel="nofollow noopener" target="_blank">superwhisper.com/linux</a>, platforms from <a href="https://superwhisper.com/docs/get-started/introduction" rel="nofollow noopener" target="_blank">their introduction</a>, and refunds from <a href="https://superwhisper.com/refund" rel="nofollow noopener" target="_blank">superwhisper.com/refund</a>, as published on December 5, 2026. Prices and platforms change; check their pages before you buy.</em></p>

<h2>HyperWhisper vs Superwhisper at a glance</h2>

<table>
  <thead>
    <tr><th></th><th>HyperWhisper</th><th>Superwhisper</th></tr>
  </thead>
  <tbody>
    <tr><td>Free plan</td><td>Free forever: local, offline transcription, no account</td><td>Free forever: unlimited dictation with local Whisper models, custom vocabulary, text replacements, up to two modes without AI processing</td></tr>
    <tr><td>Paid plan</td><td>None for the app. Optional HyperWhisper Cloud credits from $5</td><td>Pro: $8.49/month, $84.99/year, or $249.99 once (website prices)</td></tr>
    <tr><td>What paid adds</td><td>Zero-setup cloud transcription (or bring your own key for free)</td><td>Cloud models, local Parakeet and Cohere Transcribe, AI-powered modes, file transcription, BYOK, more</td></tr>
    <tr><td>Windows</td><td>Windows 10/11, x64 and ARM64</td><td>Windows 10 or later, x64 and ARM64</td></tr>
    <tr><td>Mac</td><td>macOS 14.6+, Apple Silicon or Intel</td><td>macOS 14 or later (their download page)</td></tr>
    <tr><td>Linux</td><td>Ubuntu 22.04+ / Debian 12+, amd64, GNOME or KDE, X11 and Wayland</td><td>x86-64 and ARM. Wayland (Hyprland, KDE Plasma, or GNOME) and systemd. Lists Ubuntu 24.04+, Debian 13+, Arch, Fedora, and others</td></tr>
    <tr><td>Phone</td><td>iOS app uses HyperWhisper Cloud; local models stay on Mac, Windows, and Linux</td><td>iOS and Android apps</td></tr>
    <tr><td>Local models</td><td>Whisper, Parakeet, Qwen3 ASR, Nemotron, and local Gemma cleanup in the free app</td><td>Local Whisper on Free. Parakeet and Cohere Transcribe listed as Pro</td></tr>
    <tr><td>Bring your own API keys</td><td>Yes, free</td><td>Pro</td></tr>
    <tr><td>Privacy (local path)</td><td>On-device models keep audio on the device. Open source, so you can audit the path</td><td>Their docs: with local models, nothing you say leaves the device. Source is not stated as open on the plans page</td></tr>
    <tr><td>Source code</td><td>Open source (Apache-2.0), including the cloud backend</td><td>Not stated as open source on the plans page</td></tr>
    <tr><td>Refunds</td><td>14-day money-back guarantee on unused Cloud credit value</td><td>14-day refund on individual Monthly, Annual, and Lifetime plans from the latest charge (website purchases)</td></tr>
  </tbody>
</table>

<h2>Superwhisper for Windows, Mac, and Linux</h2>

<p>People searching <strong>superwhisper windows</strong> or <strong>superwhisper for Windows</strong> are usually checking whether Superwhisper runs off the Mac. It does. Superwhisper’s introduction lists macOS, Windows, Linux, iOS, and Android. HyperWhisper also has released Windows, Mac, and Linux apps. The Superwhisper-alternative question is not “who has a desktop app”; both do. It is what is free, what stays local, and what Linux setup each app actually verifies.</p>

<p>On Linux, Superwhisper’s own page (read December 5, 2026) needs Wayland (Hyprland, KDE Plasma, or GNOME) and systemd. It lists x86-64 and ARM builds, and distros including Ubuntu 24.04+, Debian 13+, Arch, Fedora, Linux Mint, and openSUSE Tumbleweed. HyperWhisper’s verified Linux v1 matrix is narrower: Ubuntu 22.04+ or Debian 12+ on amd64, GNOME or KDE Plasma, with global shortcuts on X11 out of the box and on Wayland after the <code>hyperwhisper-input</code> group. ARM64 Linux is not supported in HyperWhisper Linux v1. See the <a href="/en/linux">Linux landing page</a> and <a href="/docs/linux-installation">Linux installation guide</a>.</p>

<h2>Pricing</h2>

<p>HyperWhisper has no paid app tier. Local transcription is free forever. You pay only if you want HyperWhisper Cloud: credits from $5 (1,000 credits per $1) at the providers' own processing cost, plus a 6% payment-processing fee at checkout. Credits expire 12 months after purchase. Or skip credits and <a href="/docs/api-keys">bring your own API key</a>.</p>

<p>Superwhisper’s docs say new users get 3,000 words of Pro features, then the app falls back to Free. Pro on superwhisper.com is $8.49 per month, $84.99 per year, or $249.99 lifetime, with one license for Macs, Windows PCs, iPhone, and Android. App Store and Google Play prices are higher, per that page. Students, educators, and non-profits can request 40% off website purchases.</p>

<h2>Local models, privacy, and BYOK</h2>

<p>On Superwhisper Free, dictation uses local Whisper models and stays on the device. Their own copy says Superwhisper works offline with those models. Parakeet, Cohere Transcribe, AI-powered modes, file transcription, and bring-your-own-key are listed as Pro features.</p>

<p>HyperWhisper includes local Whisper, NVIDIA Parakeet, Qwen3 ASR, Nemotron, and local Gemma cleanup in the free app, including on Windows and Linux. Optional cloud is pay-as-you-go, not a Superwhisper-style seat. Details are in the <a href="/docs/models">model library</a> and <a href="/docs/data-privacy">data privacy</a> guide.</p>

<p>For <strong>is Superwhisper good for privacy</strong>: both apps offer an on-device path. Superwhisper’s introduction says that with local models, nothing you say leaves the device. HyperWhisper’s local path is the same idea, and the app plus Cloud backend are Apache-2.0 on GitHub, so you can read the code. Neither product is described here as HIPAA certified.</p>

<h2>Which Superwhisper alternative should you pick?</h2>

<ul>
  <li><strong>You want iPhone and Android with one Pro license:</strong> Superwhisper lists both. HyperWhisper’s iOS app uses Cloud transcription; local models stay on the desktop download, and there is no Android app in this repo’s download page.</li>
  <li><strong>You want Parakeet, file transcription, or BYOK without Pro:</strong> HyperWhisper includes those in the free app.</li>
  <li><strong>You want ARM Linux, or Arch / Fedora / Hyprland as listed on Superwhisper’s Linux page:</strong> Superwhisper documents that matrix. HyperWhisper’s verified Linux build is Ubuntu/Debian amd64 with GNOME or KDE.</li>
  <li><strong>You want X11 shortcuts without extra setup, or Ubuntu 22.04 / Debian 12:</strong> HyperWhisper.</li>
  <li><strong>You want to read the source:</strong> HyperWhisper, app and cloud backend, is open source on <a href="https://github.com/ray-amjad/hyperwhisper-app" target="_blank" rel="noopener">GitHub</a>.</li>
  <li><strong>You are comparing Superwhisper vs Handy:</strong> see <a href="/en/blog/hyperwhisper-vs-handy-vs-fluidvoice">FluidVoice vs Handy vs HyperWhisper</a>.</li>
</ul>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux. For Wispr Flow, see <a href="/en/blog/hyperwhisper-vs-wispr-flow">Wispr Flow alternative</a>. For the category roundup, see <a href="/en/blog/best-voice-recognition-software">best voice recognition software</a>.</p>

<h2>FAQ</h2>

<h3>What is the best Superwhisper alternative?</h3>
<p>If you want a free, open-source desktop dictation app on Windows, Mac, and Linux, with local Parakeet and BYOK and no subscription, use <a href="/en/download">HyperWhisper</a>. If you need Superwhisper’s iOS and Android apps, its Pro cloud/AI modes, or the Linux distros Superwhisper lists (including ARM), stay with Superwhisper and confirm current pricing on their plans page.</p>

<h3>Does Superwhisper work on Windows?</h3>
<p>Yes. Superwhisper’s download page lists Windows 10 or later, x64 and ARM64. HyperWhisper also has a Windows 10/11 app on x64 and ARM64. Both are Superwhisper-for-Windows options; HyperWhisper does not require Pro for local Parakeet or BYOK.</p>

<h3>Is Superwhisper free?</h3>
<p>Yes, for local Whisper dictation, with the limits on their plans page (including two non-AI modes). Pro is paid.</p>

<h3>Does Superwhisper run on Linux?</h3>
<p>Yes, as of the Superwhisper Linux page read on December 5, 2026, with the Wayland and systemd requirements above. HyperWhisper’s Linux app is a separate .deb for Ubuntu 22.04+ and Debian 12+ on amd64. See <a href="/en/linux">HyperWhisper for Linux</a>.</p>
`;

export const hyperwhisperVsSuperwhisper: BlogPost = {
  locale: "en",
  slug: "hyperwhisper-vs-superwhisper",
  frontMatter: {
    title: "Superwhisper Alternative for Windows, Mac, Linux",
    description:
      "Superwhisper alternative for Windows, Mac, and Linux. Compare Superwhisper Free and Pro with HyperWhisper: pricing, local models, and privacy.",
    date: "2026-12-05T11:00:00.000Z",
    tags: ["Comparison", "Superwhisper", "Pricing"],
    slug: "hyperwhisper-vs-superwhisper",
  },
  content: "",
  html,
};

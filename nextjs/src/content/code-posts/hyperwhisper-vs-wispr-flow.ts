import type { BlogPost } from "@/src/content/blog";

// Wispr Flow facts, read 2026-12-05 from:
// https://wisprflow.ai/downloads
// https://wisprflow.ai/pricing
// https://docs.wisprflow.ai/articles/1036674442-supported-devices-and-system-requirements
// https://docs.wisprflow.ai/articles/9559327591-flow-plans-and-what-s-included
// https://docs.wisprflow.ai/articles/4678293671-feature-context-awareness
// https://docs.wisprflow.ai/articles/5810080970-offline-meeting-recording-in-notetaker
// https://docs.wisprflow.ai/articles/6478598909-using-flow-with-linux-wsl-and-terminal-applications
// HyperWhisper facts: /docs/system-requirements, /docs/linux-installation,
// /docs/models, /docs/api-keys, /docs/cloud-credits, /docs/data-privacy,
// /docs/going-open-source, messages/en.json. Do not invent accuracy
// percentages, RAM figures, funding amounts, or a $39 HyperWhisper Pro license.
const html = `
<p><strong>Updated December 5, 2026.</strong> Looking for a <strong>Wispr Flow alternative</strong>? Wispr Flow is a cloud dictation app for Mac, Windows, iPhone, and Android. It has <strong>no native Linux app</strong>. HyperWhisper is a Wispr Flow alternative with on-device models, a Linux .deb, bring-your-own-key, and no subscription for the app. This page compares platforms, privacy, local models, and pricing from each product’s own site.</p>

<p><em>Wispr Flow platforms are from <a href="https://wisprflow.ai/downloads" rel="nofollow noopener" target="_blank">wisprflow.ai/downloads</a> and <a href="https://docs.wisprflow.ai/articles/1036674442-supported-devices-and-system-requirements" rel="nofollow noopener" target="_blank">Supported devices and system requirements</a>. Plans are from <a href="https://docs.wisprflow.ai/articles/9559327591-flow-plans-and-what-s-included" rel="nofollow noopener" target="_blank">Flow plans and what's included</a> and <a href="https://wisprflow.ai/pricing" rel="nofollow noopener" target="_blank">wisprflow.ai/pricing</a>. Context and offline behaviour are from Wispr Flow’s help center, as published on December 5, 2026. Prices and platforms change; check their pages before you buy.</em></p>

<h2>HyperWhisper vs Wispr Flow at a glance</h2>

<table>
  <thead>
    <tr><th></th><th>HyperWhisper</th><th>Wispr Flow</th></tr>
  </thead>
  <tbody>
    <tr><td>Linux</td><td>Native .deb for Ubuntu 22.04+ / Debian 12+, amd64</td><td>Not supported. Downloads page: vote to prioritize Linux until a native app is ready</td></tr>
    <tr><td>Mac</td><td>macOS 14.6+, Apple Silicon or Intel</td><td>macOS 12 Monterey or later, Apple Silicon or Intel</td></tr>
    <tr><td>Windows</td><td>Windows 10/11, x64 and ARM64</td><td>Windows 10 or 11, x64. ARM / Snapdragon unsupported</td></tr>
    <tr><td>Phone</td><td>iOS app uses HyperWhisper Cloud; local models stay on desktop</td><td>iPhone (iOS 18.3+) and Android 13+</td></tr>
    <tr><td>Local / offline models</td><td>Yes: Whisper, Parakeet, Qwen3 ASR, Nemotron, local Gemma cleanup</td><td>Help center: no local-only transcription mode. Offline Notetaker recordings upload for cloud transcription when connectivity returns</td></tr>
    <tr><td>Bring your own API key</td><td>Yes, free</td><td>Not listed on the plans page</td></tr>
    <tr><td>Free plan</td><td>Unlimited local transcription, no account</td><td>$0: limited weekly dictation (exact word cap not published on the plans page) plus Notetaker with weekly meeting limits</td></tr>
    <tr><td>Paid plan</td><td>Optional Cloud credits from $5, pay as you go. No app subscription</td><td>Pro $15/user/month or $144/user/year. Growth $23–$33/user/month ($216–$312/year). Enterprise custom</td></tr>
    <tr><td>Source code</td><td>Open source (Apache-2.0), including the cloud backend</td><td>Not stated as open source on the pricing or plans pages</td></tr>
  </tbody>
</table>

<h2>Does Wispr Flow work on Linux?</h2>

<p><strong>No.</strong> Wispr Flow’s downloads page lists Linux with “Help us prioritize Linux support by casting your vote. We'll notify you when our native app is ready.” The help article <em>Supported devices and system requirements</em> says iPad, Linux, Chromebooks, virtual machines, and remote desktop environments are not supported. The WSL article is for pasting into a Linux terminal <em>from</em> Mac or Windows Flow; it states there is no native Linux application.</p>

<p>HyperWhisper ships a native Linux dictation app as an amd64 <code>.deb</code> for Ubuntu 22.04+ and Debian 12+, with GNOME or KDE Plasma as the verified desktops, offline local models, and BYOK. Install steps are on the <a href="/en/linux">Wispr Flow alternative for Linux</a> page and in the <a href="/docs/linux-installation">Linux installation guide</a>.</p>

<h2>Privacy and local models</h2>

<p>HyperWhisper’s local path keeps audio on the device after you download a model. Cloud transcription is optional: HyperWhisper Cloud (pay-as-you-go) or your own provider key. The <a href="/docs/data-privacy">data privacy</a> guide describes each path. The desktop apps and the Cloud backend are Apache-2.0 on GitHub.</p>

<p>Wispr Flow’s help center documents <strong>no local-only transcription mode</strong>. Offline Notetaker recordings are saved on the device, then uploaded for cloud transcription when connectivity returns. Context Awareness is on by default on Mac and Windows and can send on-screen text from the app you are in. Screenshots are a separate screen-capture option that is <strong>off by default</strong>; with both Context Awareness and that option enabled, Flow takes and sends a screenshot during dictation to read names. Wispr Flow recommends turning Context Awareness off in legal, healthcare, or other sensitive environments. Growth and Enterprise can add a signed BAA; HyperWhisper does not sign a BAA and is not HIPAA certified.</p>

<h2>Pricing</h2>

<p>HyperWhisper does not sell an app license. Local models are free. Optional HyperWhisper Cloud is credits from $5 (1,000 credits per $1) at the providers' own processing cost, plus a 6% payment-processing fee at checkout. Credits expire 12 months after purchase. There is no $39 one-time Pro plan anymore; that old “Pro license” was retired when the app went open source. See <a href="/docs/going-open-source">Going Open Source</a>.</p>

<p>Wispr Flow US card list prices on December 5, 2026:</p>

<ul>
  <li><strong>Free:</strong> $0, limited weekly dictation. The plans page does not publish a word number; the public pricing page calls it a weekly dictation allowance.</li>
  <li><strong>Pro:</strong> $15 per user per month, or $144 per user per year ($12/month equivalent).</li>
  <li><strong>Growth, dictation only:</strong> $23 per user per month, or $216 per year.</li>
  <li><strong>Growth with Notetaker:</strong> $33 per user per month, or $312 per year.</li>
  <li><strong>Enterprise:</strong> custom, contact sales.</li>
</ul>

<p>Students get 50% off Flow Pro, educators 40%, and non-profits a discounted rate, per Wispr Flow’s pricing FAQ. Currency on Wispr Flow follows region; the figures above are the US card list prices their docs quote.</p>

<h2>Which Wispr Flow alternative should you pick?</h2>

<ul>
  <li><strong>You need Linux dictation:</strong> HyperWhisper. Wispr Flow has no native Linux app.</li>
  <li><strong>You want on-device models or to work offline:</strong> HyperWhisper.</li>
  <li><strong>You want iPhone and Android keyboards from the same vendor, or Flow’s Notetaker:</strong> Wispr Flow lists those. HyperWhisper’s iOS app is Cloud transcription, not a system keyboard, and there is no Android app on the HyperWhisper download page.</li>
  <li><strong>You want a signed BAA / HIPAA-ready plan:</strong> Wispr Flow documents that on Growth and Enterprise. HyperWhisper does not.</li>
  <li><strong>You want to read the source, or pay only for the cloud minutes you use:</strong> HyperWhisper.</li>
</ul>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux. Linux install is on <a href="/en/linux">/en/linux</a>. For Superwhisper, see <a href="/en/blog/hyperwhisper-vs-superwhisper">Superwhisper alternative</a>.</p>

<h2>FAQ</h2>

<h3>What is the best Wispr Flow alternative?</h3>
<p>If you want local models, Linux, BYOK, and no app subscription, use <a href="/en/download">HyperWhisper</a>. If you want Wispr Flow’s iPhone/Android apps, Notetaker, or a BAA, stay with Wispr Flow and confirm current pricing on their site.</p>

<h3>Does Wispr Flow work on Linux?</h3>
<p>Not as an official native app. See <a href="/en/linux">Wispr Flow for Linux?</a> for HyperWhisper’s .deb, distros, local models, and install command.</p>

<h3>Is Wispr Flow free?</h3>
<p>Yes, with a limited weekly dictation allowance. Pro removes those limits. Check <a href="https://wisprflow.ai/pricing" rel="nofollow noopener" target="_blank">wisprflow.ai/pricing</a> for the current Free and Pro cards.</p>

<h3>Does HyperWhisper still cost $39 once?</h3>
<p>No. The old one-time Pro license is gone. The app is free and open source. You pay only for optional HyperWhisper Cloud credits.</p>
`;

export const hyperwhisperVsWisprFlow: BlogPost = {
  locale: "en",
  slug: "hyperwhisper-vs-wispr-flow",
  frontMatter: {
    title: "Wispr Flow Alternative: Linux, Privacy, Pricing",
    description:
      "Wispr Flow alternative with local models, Linux, and pay-as-you-go cloud. Compare Wispr Flow vs HyperWhisper on platforms, privacy, and pricing.",
    date: "2026-12-05T12:00:00.000Z",
    tags: ["Comparison", "Wispr Flow", "Pricing"],
    slug: "hyperwhisper-vs-wispr-flow",
  },
  content: "",
  html,
};

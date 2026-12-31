import type { BlogPost } from "@/src/content/blog";

// Aqua Voice facts, read 2026-12-31 from:
// https://aquavoice.com/pricing
// https://aquavoice.com/download
// https://aquavoice.com/llms.txt
// HyperWhisper facts: /docs/system-requirements, /docs/linux-installation,
// /docs/models, /docs/cloud-credits, /docs/data-privacy, /docs/going-open-source,
// messages/en.json, the HIPAA code post. Do not invent accuracy percentages,
// RAM figures, funding amounts, a $39 HyperWhisper Pro license, or a free
// daily cloud allowance. Do not repeat stale Outrank claims (OpenAI sharing,
// no SOC 2) that Aqua's current pages contradict.
const html = `
<p><strong>Updated December 31, 2026.</strong> <strong>HyperWhisper vs Aqua Voice:</strong> HyperWhisper is a free, open-source desktop dictation app with on-device models on Mac, Windows, and Linux. Aqua Voice is a cloud dictation app for Mac, Windows, iPhone, and Android. Aqua's download page says there is no offline mode. Pick HyperWhisper for local models, a Linux desktop app, and no app subscription. Pick Aqua if you want its iPhone and Android apps, Notetaker, or a signed BAA on Max and Business.</p>

<p><em>Aqua Voice platforms and the offline statement are from <a href="https://aquavoice.com/download" rel="nofollow noopener" target="_blank">aquavoice.com/download</a>. Plans are from <a href="https://aquavoice.com/pricing" rel="nofollow noopener" target="_blank">aquavoice.com/pricing</a>, as published on December 31, 2026. Prices and platforms change; check their pages before you buy.</em></p>

<h2>HyperWhisper vs Aqua Voice at a glance</h2>

<table>
  <thead>
    <tr><th></th><th>HyperWhisper</th><th>Aqua Voice</th></tr>
  </thead>
  <tbody>
    <tr><td>Linux desktop app</td><td>Native .deb for Ubuntu 22.04+ / Debian 12+, amd64</td><td>Not on the download page. Aqua documents a CLI on Linux; that is not a native desktop dictation app on that page</td></tr>
    <tr><td>Mac</td><td>macOS 14.6+, Apple Silicon or Intel</td><td>macOS 12.4 or later, Apple Silicon or Intel</td></tr>
    <tr><td>Windows</td><td>Windows 10/11, x64 and ARM64</td><td>Windows 10 or 11</td></tr>
    <tr><td>Phone</td><td>No public iPhone App Store app on the download page. Local models stay on desktop</td><td>iPhone (iOS 26+) and Android 10+</td></tr>
    <tr><td>Local / offline models</td><td>Yes: Whisper, Parakeet, Qwen3 ASR, Nemotron, local Gemma cleanup</td><td>Download FAQ: audio is processed in the cloud; there is no offline mode</td></tr>
    <tr><td>Free plan</td><td>Unlimited local transcription, no account</td><td>$0: 2,000 words and the first 3 Notetaker meetings, no credit card</td></tr>
    <tr><td>Paid plan</td><td>Optional Cloud credits from $5, pay as you go. No app subscription</td><td>Pro $10/month billed annually ($12 monthly). Max $19/month billed annually ($24 monthly). Business $19/seat/month billed annually</td></tr>
    <tr><td>BAA / HIPAA</td><td>Does not sign a BAA; not offered as HIPAA-compliant</td><td>Pricing FAQ: SOC 2 Type II, ISO 27001, GDPR and HIPAA programs. BAA on Max and Business</td></tr>
    <tr><td>Source code</td><td>Open source (Apache-2.0), including the cloud backend</td><td>Not stated as open source on the pricing or download pages</td></tr>
  </tbody>
</table>

<h2>Offline and privacy</h2>

<p>HyperWhisper's local path keeps audio on the device after you download a model. Cloud transcription is optional: HyperWhisper Cloud (pay-as-you-go) or your own provider key. The <a href="/docs/data-privacy">data privacy</a> guide describes each path. The desktop apps and the Cloud backend are Apache-2.0 on GitHub.</p>

<p>Aqua Voice's download FAQ states: “Aqua processes audio in the cloud, where the Avalon model runs, so there is no offline mode.” Instant Mode uses Aqua's Avalon models. Realtime Mode, on Max and Business, streams audio to a third-party realtime speech provider per Aqua's own docs. Deep Context is optional and off until you turn it on; it reads on-screen text to spell names. Privacy Mode and Zero Data Retention are documented on Aqua's pricing and trust pages — confirm the current wording there.</p>

<p>If a hospital review requires a signed BAA, Aqua's pricing FAQ says Max and Business include one. HyperWhisper does not sign a BAA and is not offered as HIPAA-compliant. Local models still keep that recording on the computer; that is a location-of-audio fact, not a certification.</p>

<h2>Pricing</h2>

<p>HyperWhisper does not sell an app license. Local models are free. Optional HyperWhisper Cloud is credits from $5 (1,000 credits per $1) at the providers' own processing cost, plus a 6% payment-processing fee at checkout. Credits expire 12 months after purchase. There is no $39 one-time Pro plan anymore; that old license was retired when the app went open source. See <a href="/docs/going-open-source">Going Open Source</a>.</p>

<p>Aqua Voice US web prices on December 31, 2026, from <a href="https://aquavoice.com/pricing" rel="nofollow noopener" target="_blank">aquavoice.com/pricing</a>:</p>

<ul>
  <li><strong>Free:</strong> $0, 2,000 words and the first 3 Notetaker meetings. No credit card.</li>
  <li><strong>Pro:</strong> $10 per month billed annually ($120/year), or $12 month to month. Unlimited words, 3 meetings a month, custom instructions, personal dictionary.</li>
  <li><strong>Max:</strong> $19 per month billed annually, or $24 month to month. Unlimited meetings, Realtime Mode, voice commands, early access.</li>
  <li><strong>Business:</strong> $19 per seat per month billed annually, or $24 monthly, 2-seat minimum. SSO, SCIM, zero data retention, team billing.</li>
</ul>

<p>Students get 70% off Pro and Max with a school email, per Aqua's pricing FAQ. One Aqua subscription covers Mac, Windows, iPhone, and Android. App Store and Google Play prices can differ from the web cards; this page quotes the web pricing page only.</p>

<h2>Which Aqua Voice alternative should you pick?</h2>

<ul>
  <li><strong>You need Linux desktop dictation:</strong> HyperWhisper. Aqua's download page lists Mac, Windows, iPhone, and Android.</li>
  <li><strong>You want on-device models or to work offline:</strong> HyperWhisper. Aqua's download FAQ says there is no offline mode.</li>
  <li><strong>You want iPhone and Android from the same vendor, or Aqua's Notetaker:</strong> Aqua lists those. HyperWhisper is not an iPhone App Store app.</li>
  <li><strong>You want a signed BAA:</strong> Aqua documents that on Max and Business. HyperWhisper does not.</li>
  <li><strong>You want to read the source, or pay only for the cloud minutes you use:</strong> HyperWhisper.</li>
</ul>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux. Linux install is on <a href="/en/linux">/en/linux</a>. For Wispr Flow, see <a href="/en/blog/hyperwhisper-vs-wispr-flow">Wispr Flow alternative</a>.</p>

<h2>FAQ</h2>

<h3>Is HyperWhisper or Aqua Voice better?</h3>
<p>It depends what you need. HyperWhisper is better if you want local models, a Linux desktop app, or no app subscription. Aqua Voice is better if you want iPhone and Android apps, Notetaker, or a BAA on Max and Business. Confirm Aqua's current prices on their site.</p>

<h3>Does Aqua Voice work offline?</h3>
<p>Aqua's download FAQ says no: audio is processed in the cloud, and there is no offline mode. HyperWhisper can transcribe with on-device models after you download them.</p>

<h3>Does Aqua Voice work on Linux?</h3>
<p>Aqua's download page lists Mac, Windows, iPhone, and Android. Aqua documents a CLI on Linux; that is not a native Linux desktop dictation app on the download page. HyperWhisper ships a native Linux .deb.</p>

<h3>Does HyperWhisper still cost $39 once?</h3>
<p>No. The old one-time Pro license is gone. The app is free and open source. You pay only for optional HyperWhisper Cloud credits.</p>
`;

export const hyperwhisperVsAquaVoice: BlogPost = {
  locale: "en",
  slug: "hyperwhisper-vs-aqua-voice",
  frontMatter: {
    title: "HyperWhisper vs Aqua Voice: Local vs Cloud",
    description:
      "HyperWhisper vs Aqua Voice: free local models vs Aqua Pro at $10/month billed annually. Offline, Linux, iPhone, and privacy from each site.",
    date: "2026-02-14T12:00:00.000Z",
    updated: "2026-12-31T12:00:00.000Z",
    tags: ["Comparison", "Aqua Voice", "Pricing"],
    slug: "hyperwhisper-vs-aqua-voice",
  },
  content: "",
  html,
};

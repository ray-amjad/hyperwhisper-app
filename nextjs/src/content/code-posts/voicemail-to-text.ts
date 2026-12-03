import type { BlogPost } from "@/src/content/blog";

// File-import facts: src/content/docs/file-transcription.mdx (macOS/Windows)
// and the transcribe how-to code post (Linux tray picker formats). HyperWhisper
// transcribes existing audio files via Transcribe File on Mac, Windows, and
// Linux; it is not a phone voicemail app, not an Android app, and file
// transcription docs have no iOS tab. Built-in Visual Voicemail / carrier
// transcription is described in general terms only. This page does not invent
// accuracy percentages, carrier prices, or HyperWhisper phone-voicemail
// features. Re-read those sources before editing a claim.
const html = `
<p><strong>Updated December 3, 2026.</strong> <strong>Convert voicemail to text</strong> in three places: on iPhone with Visual Voicemail (when your carrier includes a transcript), on Android with the Phone app, Google Voice, or a carrier visual-voicemail app, and on a computer by exporting the voicemail as audio and transcribing the file. Free options are the ones already on the phone, plus Google Voice for a Google number. There is no single app that transcribes every carrier voicemail on every phone.</p>

<h2>How to convert voicemail to text</h2>

<table>
  <thead>
    <tr>
      <th>Where</th>
      <th>What to use</th>
      <th>Free?</th>
      <th>What you get</th>
    </tr>
  </thead>
  <tbody>
    <tr>
      <td>iPhone</td>
      <td>Phone app → Voicemail (Visual Voicemail)</td>
      <td>Usually included with a plan that supports Visual Voicemail; confirm with the carrier</td>
      <td>A transcript next to the message when the carrier and plan support it</td>
    </tr>
    <tr>
      <td>Android</td>
      <td>Phone app visual voicemail, Pixel / Google features, or a carrier app</td>
      <td>Depends on the phone, region, and plan</td>
      <td>Varies: some devices show text in the inbox; others only play audio</td>
    </tr>
    <tr>
      <td>Google Voice</td>
      <td>A Google Voice number with voicemail transcripts</td>
      <td>Personal Google Voice is free; Workspace / paid numbers differ</td>
      <td>Transcripts for voicemail left on that Google Voice number, not on your carrier inbox</td>
    </tr>
    <tr>
      <td>Computer (exported file)</td>
      <td>Save the voicemail as <code>.wav</code>, <code>.mp3</code>, or <code>.m4a</code>, then transcribe the file</td>
      <td>HyperWhisper local transcription is free</td>
      <td>A transcript you can copy, edit, and keep with the audio</td>
    </tr>
  </tbody>
</table>

<h2>iPhone: Visual Voicemail</h2>

<p>On iPhone, open the Phone app and tap <strong>Voicemail</strong>. If your carrier supports Visual Voicemail, messages appear as a list instead of a dial-in greeting. When transcription is available, the text is attached to that message in the same screen. Availability depends on the carrier and the plan, not on a separate Apple App Store download. If you see only a call-to-listen prompt, transcription is not provisioned on that line.</p>

<p>Visual Voicemail is the right first try when you want to skim a callback number without installing another app. It is not a general “app to transcribe voicemail” for files you already exported, and it will not transcribe a voicemail that lives only on a work PBX.</p>

<h2>Android: Phone app, Pixel, and carrier tools</h2>

<p>Android voicemail to text is not one product. Start in the Phone app’s voicemail tab. Google Pixel phones often expose visual voicemail and related transcription in that app. Samsung and other Android brands may use the Phone app, a carrier visual-voicemail app, or nothing beyond dial-in audio. Two phones on the same carrier can disagree after an OS or app update.</p>

<p>If the Phone app has no transcript, check whether the carrier installed a visual-voicemail app, or whether the line still uses traditional voicemail. An <strong>Android voicemail to text app</strong> from a third party usually means a new number or a hosted inbox (Google Voice, a business phone product), not a magic overlay on every carrier message.</p>

<h2>Free voicemail to text</h2>

<p><strong>Free voicemail to text</strong> is usually a feature you already pay for with the phone plan, not a separate download:</p>

<ul>
  <li><strong>Built-in Visual Voicemail</strong> on iPhone or Android, when the carrier includes it.</li>
  <li><strong>Google Voice</strong> on a personal Google Voice number. Transcripts apply to that number’s voicemail, not to the SIM inbox.</li>
  <li><strong>Export plus desktop transcription</strong> if you can save the message as an audio file. Local transcription in HyperWhisper does not need an account.</li>
</ul>

<p>Hosted business-phone and “voicemail-to-email” products are a different purchase. This page does not quote their prices.</p>

<h2>App to transcribe voicemail (including a file you already have)</h2>

<p>If you searched <strong>app to transcribe voicemail</strong>, decide which audio you have:</p>

<ul>
  <li><strong>Still in the phone inbox:</strong> use Visual Voicemail or Google Voice as above. HyperWhisper cannot read the carrier inbox.</li>
  <li><strong>Already an audio file</strong> (email attachment, export, or a saved message): transcribe the file on a computer.</li>
</ul>

<p><a href="/en/download">HyperWhisper</a> is a desktop speech-to-text app for Mac, Windows, and Linux. It is not a phone voicemail client and it is not an Android app. It <em>can</em> transcribe a voicemail you have saved as a file. On the Mac, Windows, or Linux app, open <strong>Transcribe File</strong>, pick the audio, and copy the result from History. Local models keep the file on the device and have no file-size limit; HyperWhisper Cloud is optional and each engine has its own size cap. Formats: macOS accepts <code>.wav</code>, <code>.mp3</code>, <code>.m4a</code>, <code>.aiff</code>, <code>.ogg</code>, <code>.flac</code> (and extracts audio from <code>.mp4</code>, <code>.mov</code>, <code>.m4v</code>); Windows accepts <code>.wav</code>, <code>.mp3</code>, <code>.m4a</code>; Linux accepts <code>.wav</code>, <code>.mp3</code>, <code>.m4a</code>, <code>.flac</code>, <code>.ogg</code>, and <code>.webm</code>. Details: <a href="/docs/file-transcription">Transcribe a File</a> and <a href="/en/blog/how-to-transcribe-audio-to-text">how to transcribe audio to text</a>.</p>

<p>The iOS app transcribes live recordings through HyperWhisper Cloud. File import is not documented on iOS, so do not use the iPhone app as a voicemail-file transcriber.</p>

<p><a href="/en/download">Download HyperWhisper</a> for Mac, Windows, or Linux if you already have the voicemail as a file.</p>

<h2>FAQ</h2>

<h3>How do I convert voicemail to text on iPhone?</h3>
<p>Open Phone → Voicemail. If Visual Voicemail is on, look for transcript text on the message. If you only get a dial-in greeting, the carrier has not provisioned visual/transcript voicemail on that line. HyperWhisper is not an iPhone voicemail inbox.</p>

<h3>How do I get Android voicemail to text?</h3>
<p>Open the Phone app voicemail tab, then the carrier’s visual-voicemail app if one is installed. Pixel users often see transcripts there. If nothing appears, a Google Voice number (transcripts for that number) or exporting the audio to a computer are the usual next steps.</p>

<h3>Is there a free voicemail to text app?</h3>
<p>Start with the free tools already on the phone. Personal Google Voice transcribes voicemail for a Google Voice number. If you can export the message, HyperWhisper’s local <strong>Transcribe File</strong> path is free on Mac, Windows, and Linux.</p>

<h3>Can HyperWhisper transcribe a voicemail?</h3>
<p>Yes, if you have the voicemail as an audio file and you run the Mac, Windows, or Linux app. No, if you want it to replace Visual Voicemail inside the Phone app. It does not sit in the carrier inbox.</p>
`;

export const voicemailToText: BlogPost = {
  locale: "en",
  slug: "voicemail-to-text",
  frontMatter: {
    title: "Convert Voicemail to Text (iPhone & Android)",
    description:
      "Convert voicemail to text on iPhone and Android. Free Visual Voicemail, Google Voice, and how to transcribe an exported voicemail file on a computer.",
    date: "2026-12-03T18:00:00.000Z",
    tags: ["Voicemail", "Transcription", "How to"],
    slug: "voicemail-to-text",
  },
  content: "",
  html,
};

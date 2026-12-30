import type { BlogPost } from "@/src/content/blog";

import { desktopPricing } from "./hyperwhisper-desktop";

const html = `
<p>Start with one handoff between apps. For a weekly project meeting, that might be turning a spoken decision into a paragraph in a shared document and a task someone can finish.</p>

<h2>Give each app one job</h2>

<table>
  <thead><tr><th>Step</th><th>Tool</th><th>Result to check</th></tr></thead>
  <tbody>
    <tr><td>Capture</td><td>Dictation app</td><td>A sentence naming the decision, owner and due date</td></tr>
    <tr><td>Review</td><td>Shared document</td><td>One agreed version of the decision with comments resolved</td></tr>
    <tr><td>Follow up</td><td>Task tracker</td><td>One assigned task with a link back to the decision</td></tr>
  </tbody>
</table>

<p>For example, dictate “We agreed to test the new search box by Friday. The design team will bring two versions.” Copy the decision to your shared notes. Assign the test in your tracker and link the notes.</p>

<h2>Where Cloud credits enter the workflow</h2>

<p>You can dictate locally into a cloud document. Choose <strong>On Device</strong> in your HyperWhisper <a href="/docs/transcription-modes">mode</a> and turn off AI post-processing. The destination of the text does not select your transcription provider.</p>
${desktopPricing}
<p>Compare the cost of a typical week by checking your credit balance before and after the same task. Include any Cloud cleanup you use. Check your document and task apps separately for seat fees.</p>
`;

export const cloudProductivityApps: BlogPost = {
  locale: "en",
  slug: "cloud-productivity-apps",
  frontMatter: {
    title: "Cloud Productivity Apps for Turning Meeting Notes into Tasks",
    description:
      "Move a decision from dictation to a shared document and a task tracker. See which steps use HyperWhisper Cloud credits.",
    date: "2026-12-30T00:00:00.000Z",
    tags: ["Productivity", "Cloud", "Dictation"],
    slug: "cloud-productivity-apps",
  },
  content: "",
  html,
};

#!/usr/bin/env node
// Customer-facing text stays short: at most 40 words in one block (a paragraph,
// a list item, a card description). Only text this branch adds or rewords is
// checked; text that is already on the base passes.
//
//   node tools/check-copy-length.mjs [--base origin/main]
//   node tools/check-copy-length.mjs --self-test
//
// A block that must be longer says why, in a comment within the three lines
// above it: `copy-length: <reason>`. JSON has no comments: use REASONS below.
import { execFileSync } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { createRequire } from "node:module";
import path from "node:path";
import { fileURLToPath } from "node:url";

const LIMIT = 40;
const READ = /^nextjs\/(app|components)\/.*(\.tsx|(copy|faq|email|notice|template|message|label|content|meta).*\.ts)$|^nextjs\/messages\/en\.json$|^app\/macos\/hyperwhisper\/Localizations\/Base\.lproj\/Localizable\.strings$/i;
// Not covered: legal pages, blog posts, guides, comparison pages, lessons and staff pages.
const SKIP = /\.(test|spec|stories)\.|\/(admin|staff|docs|blog|legal|terms|privacy|refund|changelog|alternatives|compare)/i;
const REASONS = {}; // "path/file.json:key.of.text": "why it must be longer"
const UP = "..";
const TYPESCRIPT_FROM = "nextjs";

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), UP);
let ts; // loaded only when code changed: the text files need no install
const INLINE = /^(a|b|i|em|strong|span|code|button|kbd|br|small|u|.*Link|Code|CodeChip)$/;
const REASON = /copy-length:\s*\S.{9,}/;

const words = (text) => text.split(/\s+/).filter((w) => /[\p{L}\p{N}]/u.test(w)).length;
const clean = (text) => text.replace(/\s+/g, " ").trim();
// A string can hold several blocks: blank lines, list items, HTML paragraphs.
// One new line alone does not start a block: templates wrap their lines.
const blocks = (text) => text.split(/\n\s*\n|\n(?=\s*(?:[•*-]|\d+[.)])\s)|<\/?(?:p|li|ul|ol|div|h\d|td|tr|br)\b[^>]*>/i).map((b) => clean(b.replace(/<[^>]+>/g, "")));
// Not class names, style sheets, SVG paths or markup: most of it is plain words
// and numbers. Text with sentences may hold more names, codes and hyphens.
const isProse = (text) => {
  const all = text.split(" ");
  const plain = all.filter((w) => /^[("'“‘*[$€£+-]*(?:[\p{L}\p{M}’']+|\d[\d.,:]*\p{L}{0,2}%?)[)"'”’*\].,:;?!…]*$/u.test(w)).length;
  const sentences = /[\p{L}\p{N}%)][.?!](\s|$)/u.test(text);
  const spelled = all.filter((w) => /\p{L}{2}/u.test(w)).length; // SVG paths have none
  if (spelled < all.length * 0.25) return false;
  return plain >= all.length * (sentences ? 0.3 : 0.6) && (text.match(/(?:^|[;{])\s*[a-z-]+:\s*[^;:]{1,60}(?=;)/g) ?? []).length < 3;
};

function fromCode(file, source) {
  ts ??= createRequire(path.join(ROOT, TYPESCRIPT_FROM, "package.json"))("typescript");
  const found = [];
  const sf = ts.createSourceFile(file, source, ts.ScriptTarget.Latest, true, file.endsWith("x") ? ts.ScriptKind.TSX : ts.ScriptKind.TS);
  const add = (node, text) => {
    const line = sf.getLineAndCharacterOfPosition(node.getStart()).line + 1;
    for (const block of blocks(text)) found.push({ line, text: block });
  };
  const template = (n) => n.head.text + n.templateSpans.map((s) => `{…}${s.literal.text}`).join("");
  const joined = (n) =>
    ts.isParenthesizedExpression(n) ? joined(n.expression)
    : ts.isBinaryExpression(n) ? joined(n.left) + joined(n.right)
    : ts.isStringLiteralLike(n) ? n.text
    : ts.isTemplateExpression(n) ? template(n)
    : "{…}";
  const isPlus = (n) => n && ts.isBinaryExpression(n) && n.operatorToken.kind === ts.SyntaxKind.PlusToken;
  const tag = (n) => (ts.isJsxElement(n) ? n.openingElement : n).tagName.getText();
  const isInline = (n) =>
    ts.isJsxText(n) || ts.isJsxExpression(n) || ((ts.isJsxElement(n) || ts.isJsxSelfClosingElement(n)) && INLINE.test(tag(n)));
  const inlineText = (n) => {
    if (ts.isJsxText(n)) return clean(` ${n.text} `) ? n.text.replace(/\s+/g, " ") : "";
    if (ts.isJsxExpression(n)) return n.expression ? joined(n.expression) : "";
    if (ts.isJsxElement(n)) return n.children.map(inlineText).join("");
    return tag(n) === "br" ? "<br>" : " ";
  };
  const visit = (node) => {
    if (ts.isImportDeclaration(node)) return;
    // Text for developers and models, not for customers.
    if (ts.isCallExpression(node) && /(^|\.)(describe|cn|cva|log|warn|error|debug|info|sql)$/.test(node.expression.getText())) return;
    if (ts.isJsxAttribute(node) && /class(Name)?$/i.test(node.name.getText())) return;
    if (ts.isTaggedTemplateExpression(node) && /sql|css/i.test(node.tag.getText())) return;
    const isBlock = ts.isJsxElement(node) && /^(p|li|dd|dt|td|h\d)$/.test(tag(node));
    if ((ts.isJsxElement(node) || ts.isJsxFragment(node)) && (isBlock || node.children.some((c) => ts.isJsxText(c) && c.text.trim()))) {
      // Runs of text and inline tags make one block; a block tag ends it.
      let run = [];
      const flush = () => {
        const first = run.find((c) => !ts.isJsxText(c) || c.text.trim());
        if (first) add(first, run.map(inlineText).join(""));
        run = [];
      };
      const nested = ts.isJsxElement(node) && INLINE.test(tag(node)) && node.parent && (ts.isJsxElement(node.parent) || ts.isJsxFragment(node.parent)) && node.parent.children.some((c) => ts.isJsxText(c) && c.text.trim());
      if (!nested) {
        for (const child of node.children) isInline(child) ? run.push(child) : flush();
        flush();
      }
    }
    if (isPlus(node) && !isPlus(node.parent)) add(node, joined(node));
    else if (!isPlus(node.parent)) {
      if (ts.isStringLiteralLike(node)) add(node, node.text);
      else if (ts.isTemplateExpression(node)) add(node, template(node));
    }
    ts.forEachChild(node, visit);
  };
  visit(sf);
  return found;
}

function fromJson(file, source) {
  const found = [];
  const walk = (value, key) => {
    if (typeof value === "string") for (const text of blocks(value)) found.push({ line: key, text, reason: REASONS[`${file}:${key}`] });
    else if (value && typeof value === "object") for (const [k, v] of Object.entries(value)) walk(v, key ? `${key}.${k}` : k);
  };
  walk(JSON.parse(source), "");
  return found;
}

function fromStrings(source) {
  const found = [];
  source.split("\n").forEach((row, i) => {
    const value = row.match(/^\s*"(?:[^"\\]|\\.)*"\s*=\s*"((?:[^"\\]|\\.)*)"\s*;/)?.[1];
    if (value) for (const text of blocks(value.replace(/\\n/g, "\n"))) found.push({ line: i + 1, text });
  });
  return found;
}

function readBlocks(file, source) {
  const found = file.endsWith(".json") ? fromJson(file, source) : file.endsWith(".strings") ? fromStrings(source) : fromCode(file, source);
  return found.filter((b) => isProse(b.text));
}

function tooLong(file, source, known = new Set()) {
  const rows = source.split("\n");
  const seen = new Set();
  return readBlocks(file, source).filter((b) => {
    if (words(b.text) <= LIMIT || known.has(b.text) || seen.has(b.text)) return false;
    seen.add(b.text);
    if (b.reason) return false;
    return typeof b.line !== "number" || !rows.slice(Math.max(0, b.line - 4), b.line).some((row) => REASON.test(row));
  });
}

function selfTest() {
  const long = `${"word ".repeat(40)}end.`;
  const short = `${"word ".repeat(39)}end.`;
  const cases = [
    ["40 words pass", `<p>${short}</p>`, 0],
    ["41 words fail", `<p>${long}</p>`, 1],
    ["bold and links count with their paragraph", `<p>${short} <b>one</b> <Link to="/">two</Link></p>`, 1],
    ["two paragraphs are two blocks", `<div><p>${short}</p><p>${short}</p></div>`, 0],
    ["a line break starts a block", `<p>${short}<br />${short}</p>`, 0],
    ["a string in an attribute", `<Card description="${long}" />`, 1],
    ["blank lines in a string", `<Card description={"${short}\\n\\n${short}"} />`, 0],
    ["numbers are words", `<p>${"3 jobs, ".repeat(21)}</p>`, 1],
    ["SVG paths are not text", `<path d="${"M12 3.5L4 8 0 1.5z ".repeat(12)}" />`, 0],
    ["hyphens and labels", `<p>Price: $5; Fee: 6%. ${"up-to-date word ".repeat(20)}.</p>`, 1],
    ["no punctuation", `<p>${"word ".repeat(41)}</p>`, 1],
    ["a paragraph of inline tags only", `<p><b>${"word ".repeat(25)}</b><i>${"word ".repeat(25)}</i></p>`, 1],
    ["lines that only wrap are one block", "<Mail html={`<p>" + "word ".repeat(21) + "\n" + "word ".repeat(21) + "</p>`} />", 1],
    ["list items in a string are blocks", `<Card description={"${short}\\n- ${short}"} />`, 0],
    ["style sheets are not text", `<Card css={"${"color: red; margin: 0 auto; ".repeat(15)}"} />`, 0],
    ["joined strings", `<Card description={"${short}" + " and more."} />`, 1],
    ["class names are not text", `<p className="${long}">Hi.</p>`, 0],
    ["class names in a constant", `<Card look={"${"flex min-w-0 md:px-4 text-sm ".repeat(12)}"} />`, 0],
    ["a written reason passes", `<div>\n{/* copy-length: the law asks for this sentence */}\n<p>${long}</p></div>`, 0],
    ["an empty reason fails", `<div>\n{/* copy-length: */}\n<p>${long}</p></div>`, 1],
  ];
  const wrong = cases.filter(([, jsx, want]) => tooLong("case.tsx", `export const x = (${jsx});`).length !== want).map(([name]) => name);
  if (tooLong("case.tsx", `export const x = <p>${long}</p>;`, new Set([long])).length) wrong.push("text already on the base passes");
  if (tooLong("case.json", JSON.stringify({ a: { b: long } })).length !== 1) wrong.push("JSON");
  if (tooLong("case.strings", `"key" = "${long}";`).length !== 1) wrong.push("a .strings file");
  if (wrong.length) throw new Error(`self-test failed: ${wrong.join("; ")}`);
  console.log("copy length: self-test passed");
}

function main() {
  if (process.argv.includes("--self-test")) return selfTest();
  const at = process.argv.indexOf("--base");
  const git = (...args) => execFileSync("git", args, { cwd: ROOT, encoding: "utf8", maxBuffer: 1 << 28, stdio: ["ignore", "pipe", "pipe"] });
  const base = git("merge-base", at > 0 ? process.argv[at + 1] : "origin/main", "HEAD").trim();
  const changed = git("diff", "--name-only", "--no-renames", base).split("\n").filter((f) => READ.test(f) && !SKIP.test(f));
  const known = new Set();
  for (const file of changed) {
    let before;
    try { before = git("show", `${base}:${file}`); } catch { continue; } // a new file
    for (const b of readBlocks(file, before)) known.add(b.text);
  }
  let count = 0;
  for (const file of changed) {
    if (!existsSync(path.join(ROOT, file))) continue;
    for (const b of tooLong(file, readFileSync(path.join(ROOT, file), "utf8"), known)) {
      count++;
      console.log(`${file}:${b.line}  ${words(b.text)} words\n    ${b.text}\n`);
    }
  }
  if (!count) return console.log(`copy length: ok (${changed.length} changed files read)`);
  console.log(`${count} new ${count === 1 ? "text is" : "texts are"} longer than ${LIMIT} words. Shorten: one idea per sentence, what to do first,`);
  console.log("nothing about how it works inside. A text that must be longer: `copy-length: <reason>` in a comment above it.");
  process.exitCode = 1;
}
main();

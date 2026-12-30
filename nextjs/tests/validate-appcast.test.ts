import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { copyFileSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const validator = fileURLToPath(new URL("../scripts/validate-appcast.js", import.meta.url));

test("the checked-in macOS feed passes, including historical two-part versions", () => {
  const result = spawnSync(process.execPath, [validator], { encoding: "utf8" });
  assert.equal(result.status, 0, result.stderr);
});

function validate(versions: string[]) {
  const dir = mkdtempSync(join(tmpdir(), "mac-appcast-"));
  try {
    mkdirSync(join(dir, "scripts"));
    mkdirSync(join(dir, "public"));
    const script = join(dir, "scripts", "validate-appcast.js");
    copyFileSync(validator, script);
    const items = versions.map((version, index) => `<item>
      <title>${version}</title>
      <sparkle:version>${121 - index}</sparkle:version>
      <sparkle:shortVersionString>${version}</sparkle:shortVersionString>
      <enclosure url="https://builds.hyperwhisper.com/hyperwhisper-${version}.dmg"/>
    </item>`);
    writeFileSync(join(dir, "public", "appcast.xml"),
      `<rss xmlns:sparkle="http://www.andymatuschak.org/xml-namespaces/sparkle"><channel>${items.join("")}</channel></rss>`);
    return spawnSync(process.execPath, [script], {
      encoding: "utf8",
      env: { ...process.env, NODE_PATH: fileURLToPath(new URL("../node_modules", import.meta.url)) },
    });
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

test("short versions decrease numerically, including across digit boundaries", () => {
  const result = validate(["2.51.0", "2.50.0", "2.9.9"]);
  assert.equal(result.status, 0, result.stderr);
});

for (const versions of [
  ["2.50.0", "2.50.0"],
  ["2.5.0", "2.50.0"],
  ["2.51.0", "2.12.0", "2.12"],
  ["2.51.x", "2.50.0"],
]) {
  test(`rejects ${versions.join(" above ")} despite descending builds`, () => {
    const result = validate(versions);
    assert.equal(result.status, 1, result.stdout);
    assert.match(result.stderr, /sparkle:shortVersionString/);
  });
}

import { test } from "node:test";
import assert from "node:assert/strict";
import { currentUnits, compare, formatProblems, LOCK } from "../build/sources.mjs";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, relative } from "node:path";
import { hashSource, REPO } from "../build/lib/util.mjs";

test("every public page matches the fingerprints in sources.lock.json", () => {
  const units = currentUnits();
  const lock = JSON.parse(readFileSync(LOCK, "utf8"));
  const problems = compare(units, lock);
  assert.equal(problems.length, 0, `\n${formatProblems(problems)}\n`);
});

test("a changed source is reported with the page and the source", () => {
  const units = currentUnits();
  const lock = JSON.parse(readFileSync(LOCK, "utf8"));
  const key = "tour/4-a-transfer-that-fails";
  const source = Object.keys(lock.units[key].sources)[0];
  lock.units[key].sources[source] = "0".repeat(64);
  const problems = compare(units, lock);
  assert.equal(problems.length, 1);
  assert.deepEqual([problems[0].key, problems[0].kind, problems[0].source], [key, "changed", source]);
  const message = formatProblems(problems);
  assert.match(message, /tour\/4-a-transfer-that-fails/);
  assert.match(message, new RegExp(source.replace(/[.*+?^${}()|[\]\\/]/g, "\\$&")));
  assert.match(message, /make docs-public-ack/);
});

test("a page with no acknowledgement and a deleted page are both reported", () => {
  const units = currentUnits();
  const lock = JSON.parse(readFileSync(LOCK, "utf8"));
  delete lock.units.home;
  lock.units["gone-page"] = { pages: {}, sources: {} };
  const kinds = compare(units, lock).map((p) => `${p.key}:${p.kind}`).sort();
  assert.deepEqual(kinds, ["gone-page:orphan", "home:new"]);
});

test("a dependency bump inside a folder source leaves its fingerprint alone, while code in the folder and a manifest cited by name still count", () => {
  const dir = mkdtempSync(join(tmpdir(), "lab-fingerprint-"));
  try {
    const folder = relative(REPO, dir);
    const manifest = relative(REPO, join(dir, "Lab.Sample.csproj"));
    writeFileSync(join(dir, "Handler.cs"), "class Handler {}\n");
    writeFileSync(join(dir, "Lab.Sample.csproj"), "<PackageReference Include=\"A\" Version=\"1.0.0\" />\n");
    writeFileSync(join(dir, "package-lock.json"), "{\"lockfileVersion\": 3}\n");
    writeFileSync(join(dir, "packages.lock.json"), "{\"version\": 1}\n");
    const before = hashSource(folder);
    const manifestBefore = hashSource(manifest);

    writeFileSync(join(dir, "Lab.Sample.csproj"), "<PackageReference Include=\"A\" Version=\"1.0.1\" />\n");
    writeFileSync(join(dir, "package-lock.json"), "{\"lockfileVersion\": 3, \"bumped\": true}\n");
    writeFileSync(join(dir, "packages.lock.json"), "{\"version\": 1, \"bumped\": true}\n");
    assert.equal(hashSource(folder), before);
    assert.notEqual(hashSource(manifest), manifestBefore);

    writeFileSync(join(dir, "Handler.cs"), "class Handler { void Run() {} }\n");
    assert.notEqual(hashSource(folder), before);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});

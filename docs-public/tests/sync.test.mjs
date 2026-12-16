import { test } from "node:test";
import assert from "node:assert/strict";
import { currentUnits, compare, formatProblems, LOCK } from "../build/sources.mjs";
import { existsSync, readFileSync } from "node:fs";
import { join, relative } from "node:path";
import { REPO, walkFiles } from "../build/lib/util.mjs";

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

test("a dependency version bump touches no source a public page cites", () => {
  const props = readFileSync(join(REPO, "Directory.Build.props"), "utf8");
  assert.match(props, /<ManagePackageVersionsCentrally>\s*true\s*<\/ManagePackageVersionsCentrally>/);

  const lock = JSON.parse(readFileSync(LOCK, "utf8"));
  const sources = [...new Set(Object.values(lock.units).flatMap((unit) => Object.keys(unit.sources)))];
  const problems = [];
  for (const source of sources) {
    const abs = join(REPO, source);
    if (!existsSync(abs)) continue;
    for (const file of walkFiles(abs)) {
      const rel = relative(REPO, file);
      if (/(^|\/)(Directory\.Packages\.props|packages\.lock\.json|package-lock\.json)$/.test(rel)) {
        problems.push(`${source}: ${rel} is where versions change`);
      } else if (/\.csproj$/.test(rel) && /<Package(Reference|Version)\b[^>]*\b(Version|VersionOverride)\s*=/.test(readFileSync(file, "utf8"))) {
        problems.push(`${source}: ${rel} sets a package version, which central package management keeps in Directory.Packages.props`);
      }
    }
  }
  assert.deepEqual(problems, []);
});

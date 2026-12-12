import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { execFileSync } from "node:child_process";
import { join } from "node:path";
import { PUBLIC, REPO, hashSource, sha } from "./lib/util.mjs";
import { LOCALES } from "./lib/ui.mjs";
import { loadContent } from "./lib/model.mjs";

export const LOCK = join(PUBLIC, "sources.lock.json");

export function currentUnits() {
  const content = loadContent();
  const units = {};
  for (const loc of LOCALES) {
    for (const u of content[loc].units) {
      const key = u.file.replace(/^[a-z]+\//, "").replace(/\.md$/, "");
      const entry = (units[key] ??= { files: [], sources: {}, missing: [] });
      entry.files.push(u.file);
      for (const s of u.sources) {
        const h = hashSource(s);
        if (h === null) entry.missing.push(s);
        else entry.sources[s] = h;
      }
      entry.pages = { ...(entry.pages ?? {}), [loc]: sha(readFileSync(join(PUBLIC, "content", u.file))).slice(0, 16) };
    }
  }
  return units;
}

export function compare(units, lock) {
  const problems = [];
  for (const [key, u] of Object.entries(units)) {
    for (const m of u.missing) problems.push({ key, files: u.files, kind: "missing", source: m });
    const locked = lock.units?.[key];
    if (!locked) { problems.push({ key, files: u.files, kind: "new" }); continue; }
    for (const [s, h] of Object.entries(u.sources)) {
      if (!(s in locked.sources)) problems.push({ key, files: u.files, kind: "added", source: s });
      else if (locked.sources[s] !== h) problems.push({ key, files: u.files, kind: "changed", source: s });
    }
    for (const s of Object.keys(locked.sources)) if (!(s in u.sources) && !u.missing.includes(s)) problems.push({ key, files: u.files, kind: "removed", source: s });
  }
  for (const key of Object.keys(lock.units ?? {})) if (!units[key]) problems.push({ key, files: [], kind: "orphan" });
  return problems;
}

export function formatProblems(problems) {
  const byKey = new Map();
  for (const p of problems) (byKey.get(p.key) ?? byKey.set(p.key, []).get(p.key)).push(p);
  const label = { changed: "changed", added: "added to the page but never acknowledged", removed: "no longer listed", missing: "listed but does not exist", new: "page has no acknowledged sources yet", orphan: "page was removed, lock entry is stale" };
  const lines = [`docs-public: ${byKey.size} public page(s) may be out of date`];
  for (const [key, list] of byKey) {
    lines.push(`  ${key}  (${[...new Set(list.flatMap((p) => p.files))].join(", ") || "no file"})`);
    for (const p of list) lines.push(`    ${label[p.kind]}${p.source ? `: ${p.source}` : ""}`);
  }
  lines.push("", "A source of a public page changed. Read the page in both languages, edit it if the behavior or the numbers changed,", "then run: make docs-public-ack   (it records the new fingerprints in docs-public/sources.lock.json)");
  return lines.join("\n");
}

function uncommittedSources(units) {
  const paths = [...new Set(Object.values(units).flatMap((u) => Object.keys(u.sources)))];
  try {
    const out = execFileSync("git", ["status", "--porcelain", "--", ...paths], { cwd: REPO, encoding: "utf8" });
    return out.split("\n").filter(Boolean).map((l) => l.slice(3));
  } catch { return []; }
}

const [, , cmd] = process.argv;
if (cmd === "check" || cmd === "ack" || cmd === "list") {
  const units = currentUnits();
  if (cmd === "list") {
    for (const [k, u] of Object.entries(units)) console.log(k, Object.keys(u.sources).length);
  } else if (cmd === "ack") {
    const missing = Object.entries(units).flatMap(([k, u]) => u.missing.map((m) => `${k}: ${m}`));
    if (missing.length) { console.error(`docs-public: cannot acknowledge, sources do not exist:\n  ${missing.join("\n  ")}`); process.exit(1); }
    const lock = { version: 1, units: Object.fromEntries(Object.entries(units).map(([k, u]) => [k, { pages: u.pages, sources: Object.fromEntries(Object.entries(u.sources).sort(([a], [b]) => a.localeCompare(b))) }])) };
    writeFileSync(LOCK, `${JSON.stringify(lock, null, 2)}\n`);
    const dirty = uncommittedSources(units);
    if (dirty.length) console.warn(`docs-public: note, these sources have uncommitted changes, so the lock records the working tree:\n  ${dirty.join("\n  ")}\nCommit them with the lock, or CI will compare a different file.`);
    console.log(`docs-public: acknowledged ${Object.keys(units).length} pages in sources.lock.json`);
  } else {
    const lock = existsSync(LOCK) ? JSON.parse(readFileSync(LOCK, "utf8")) : { units: {} };
    const problems = compare(units, lock);
    if (problems.length) { console.error(formatProblems(problems)); process.exit(1); }
    console.log(`docs-public: ${Object.keys(units).length} pages, every source matches sources.lock.json`);
  }
}

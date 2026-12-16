import { test } from "node:test";
import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { REPO } from "../build/lib/util.mjs";
import { missingTests, tablesOf } from "./evidence.test.mjs";

const read = (rel) => readFileSync(join(REPO, rel), "utf8");

export const TOUR_PAGES = [["docs-public/content/en/walkthrough.md", "en"], ["docs-public/content/pt/walkthrough.md", "pt"]];
const README = [["README.md", "en"], ["README.pt-BR.md", "pt"]];
const MINUTES = 12;
const STOPS = 5;
const WORDS = {
  en: { claim: "Claim", evidence: "Evidence", measured: "Measured:", to: "to", notProven: "does not prove", passed: "test executions passed", skipped: "were skipped" },
  pt: { claim: "Afirmação", evidence: "Evidência", measured: "Medido:", to: "a", notProven: "não prova", passed: "execuções de teste passaram", skipped: "foram puladas" },
};
const REPO_PATH = /^(?:src|tests|docs|scripts|clients|infra|deploy|contracts|docs-public|docs-site)\/[\w./-]+$/;

const minutes = (clock) => {
  const [m, s] = clock.split(":").map(Number);
  return m + s / 60;
};
const digitsOf = (text) => text.replace(/(\d)[.,](?=\d{3}\b)/g, "$1");
const numbersIn = (text) => [...digitsOf(text).matchAll(/\d+/g)].map((m) => m[0]);
const spans = (text) => [...text.matchAll(/`([^`]+)`/g)].map((m) => m[1]);
const WINDOW = 2;

export function sentenceWindows(doc) {
  const windows = [];
  for (const paragraph of doc.split(/\n\s*\n/)) {
    const sentences = paragraph.split(/(?<=[.!?])\s+|\n/).filter((x) => x.trim());
    for (let i = 0; i < sentences.length; i++) windows.push(new Set(numbersIn(sentences.slice(i, i + WINDOW).join(" "))));
  }
  return windows;
}

export function stopsOf(text, lang) {
  const w = WORDS[lang];
  const heading = new RegExp(`^## (\\d+)\\. (.+) \\((\\d+:\\d\\d) ${w.to} (\\d+:\\d\\d)\\) \\{#([\\w-]+)\\}$`);
  const stops = [];
  let current = null;
  for (const line of text.split("\n")) {
    if (line.startsWith("## ")) {
      const m = heading.exec(line);
      current = m ? { n: Number(m[1]), title: m[2], from: minutes(m[3]), to: minutes(m[4]), id: m[5], body: [] } : null;
      if (current) stops.push(current);
    } else if (current) current.body.push(line);
  }
  return stops.map((s) => ({ ...s, body: s.body.join("\n") }));
}

export function tourProblems(text, lang, { readSource, exists = (rel) => existsSync(join(REPO, rel)), readDoc = read, run = referenceRun() } = {}) {
  const w = WORDS[lang];
  const problems = [];
  const stops = stopsOf(text, lang);
  if (stops.length !== STOPS) problems.push(`${lang}: ${stops.length} stops, expected ${STOPS}`);
  let clock = 0;
  stops.forEach((s, i) => {
    if (s.n !== i + 1) problems.push(`${lang} stop ${s.n}: numbered out of order`);
    if (s.from !== clock) problems.push(`${lang} stop ${s.n}: starts at ${s.from}, the previous one ended at ${clock}`);
    if (s.to <= s.from) problems.push(`${lang} stop ${s.n}: ends before it starts`);
    clock = s.to;
    if (!s.body.includes(w.notProven)) problems.push(`${lang} stop ${s.n}: says nothing about what it ${w.notProven}`);
    const table = tablesOf(s.body).find((t) => t.head[0] === w.claim && t.head[1] === w.evidence);
    if (!table || table.rows.length < 2) problems.push(`${lang} stop ${s.n}: needs a ${w.claim} and ${w.evidence} table with at least two rows`);
    for (const row of table?.rows ?? []) problems.push(...evidenceProblems(row, `${lang} stop ${s.n}`, w, { readSource, exists, readDoc, run }));
  });
  if (stops.length && clock !== MINUTES) problems.push(`${lang}: the stops end at ${clock} minutes, not ${MINUTES}`);
  for (const path of spans(text).filter((x) => REPO_PATH.test(x))) if (!exists(path)) problems.push(`${lang}: ${path} does not exist`);
  return problems;
}

function evidenceProblems(row, where, w, { readSource, exists, readDoc, run }) {
  const [claim, evidence] = row;
  const label = `${where} "${claim}"`;
  if (evidence.startsWith(w.measured)) {
    const docs = spans(evidence).filter((x) => /^docs\/.+\.md$/.test(x));
    if (!docs.length) return [`${label}: a measured number must name the docs/ page that records it`];
    const missing = docs.filter((d) => !exists(d));
    if (missing.length) return missing.map((d) => `${label}: ${d} does not exist`);
    const recorded = new Set(docs.flatMap((d) => numbersIn(readDoc(d))));
    const said = numbersIn(evidence.replace(/`[^`]*`/g, ""));
    if (!said.length) return [`${label}: measured, but quotes no number`];
    const absent = said.filter((n) => !recorded.has(n));
    if (absent.length) return absent.map((n) => `${label}: ${n} does not appear in ${docs.join(", ")}`);
    if (said.includes(run.id)) return [];
    const together = docs.some((d) => sentenceWindows(readDoc(d)).some((found) => said.every((n) => found.has(n))));
    return together ? [] : [`${label}: ${said.join(", ")} never appear together within ${WINDOW} consecutive sentences of one paragraph of ${docs.join(", ")}`];
  }
  const refs = refsOf(evidence);
  if (!refs.length) return [`${label}: names neither a test file and method nor a measured number`];
  return missingTests(refs, readSource).map((m) => `${label}: ${m}`);
}

export function refsOf(cell) {
  const refs = [];
  let file = null;
  for (const span of spans(cell)) {
    if (/^tests\/.+\.cs$/.test(span)) file = span;
    else if (file && /^\w+$/.test(span)) refs.push(`${file}#${span}`);
  }
  return refs;
}

export function evidenceList(text, lang) {
  return stopsOf(text, lang).map((s) => [s.from, s.to, s.id, ...tablesOf(s.body).flatMap((t) => t.rows.map((r) => (r[1].startsWith(WORDS[lang].measured) ? numbersIn(r[1]).join(" ") : refsOf(r[1]).join(" "))))]);
}

export function referenceRun() {
  const study = read("docs/REQUISITOS.md");
  const id = /actions\/runs\/(\d+)/.exec(study)?.[1];
  const table = tablesOf(study).find((t) => t.head[0] === "Etapa do CI");
  const total = table?.rows.find((r) => r[0] === "Total");
  if (!id || !total) throw new Error("docs/REQUISITOS.md lost its reference run table");
  const [passed, skipped, failed] = total.slice(1).map((c) => Number(c.replace(/[.,\s]/g, "")));
  return { id, passed, skipped, failed };
}

export function countProblems(text, lang, run, where) {
  const format = (n) => n.toLocaleString(lang === "pt" ? "pt-BR" : "en-US");
  const w = WORDS[lang];
  const problems = [];
  if (!text.includes(run.id)) problems.push(`${where}: does not name the reference run ${run.id}`);
  if (!text.includes(`${format(run.passed)} ${w.passed}`)) problems.push(`${where}: does not quote "${format(run.passed)} ${w.passed}"`);
  if (!text.includes(`${format(run.skipped)} ${w.skipped}`)) problems.push(`${where}: does not quote "${format(run.skipped)} ${w.skipped}"`);
  return problems;
}

test("the tour has five stops that add up to twelve minutes, and every claim names a test that exists or a number its document records", () => {
  for (const [file, lang] of TOUR_PAGES) assert.deepEqual(tourProblems(read(file), lang), [], file);
});

test("both languages make the same claims, in the same order and at the same times", () => {
  const [[enFile, en], [ptFile, pt]] = TOUR_PAGES;
  assert.deepEqual(evidenceList(read(ptFile), pt), evidenceList(read(enFile), en));
});

test("the tour and both READMEs quote the test count of the reference run, not a local one", () => {
  const run = referenceRun();
  assert.equal(run.failed, 0, "the reference run must have no failure");
  for (const [file, lang] of [...TOUR_PAGES, ...README]) assert.deepEqual(countProblems(read(file), lang, run, file), [], file);
});

test("a renamed test, a missing path, a number no document records, a claim with no evidence and a broken clock are each caught", () => {
  const [file, lang] = TOUR_PAGES[0];
  const page = read(file);
  assert.deepEqual(tourProblems(page, lang), []);

  const ref = refsOf(page)[0];
  const [testFile, method] = ref.split("#");
  const renamed = (f) => (existsSync(join(REPO, f)) ? (f === testFile ? read(f).replace(new RegExp(`\\b${method}\\b`, "g"), `${method}_renamed`) : read(f)) : null);
  assert.ok(tourProblems(page, lang, { readSource: renamed }).some((p) => p.includes(`${ref}: no test method with that name`)));

  const gone = (rel) => rel !== testFile && existsSync(join(REPO, rel));
  assert.ok(tourProblems(page, lang, { exists: gone }).some((p) => p.includes(`${testFile} does not exist`)));

  const inflated = page.replace("40% of reconciliation calls", "41% of reconciliation calls");
  assert.ok(tourProblems(inflated, lang).some((p) => p.includes("41 does not appear in docs/SLO.md")));

  const slower = page.replace("fired in about 2 minutes", "fired in about 3 minutes");
  assert.ok(tourProblems(slower, lang).some((p) => p.includes("40, 503, 3 never appear together within 2 consecutive sentences of one paragraph of docs/SLO.md")));

  const hourly = page.replace("fired in about 2 minutes", "fired in about 60 minutes");
  assert.ok(tourProblems(hourly, lang).some((p) => p.includes("40, 503, 60 never appear together")));

  const bare = page.replace("| Two withdrawals racing on one account never overdraw it | `tests/Integration/Lab.Accounts.IntegrationTests/AccountsPersistenceTests.cs` `Concurrent_withdrawals_over_the_real_event_store_never_overdraw` |", "| Two withdrawals racing on one account never overdraw it | Trust us |");
  assert.ok(tourProblems(bare, lang).some((p) => p.includes("names neither a test file and method nor a measured number")));

  const late = page.replace("(2:00 to 4:30)", "(2:00 to 5:30)");
  assert.ok(tourProblems(late, lang).some((p) => p.includes("starts at 4.5, the previous one ended at 5.5")));

  const sixth = `${page}\n## 6. One more (12:00 to 13:00) {#more}\n`;
  assert.ok(tourProblems(sixth, lang).some((p) => p.includes("6 stops, expected 5")));

  const silent = page.replace("This stop does not prove anything about a real bank", "This stop is about a real bank");
  assert.ok(tourProblems(silent, lang).some((p) => p.includes("stop 3: says nothing about what it does not prove")));

  const run = referenceRun();
  assert.deepEqual(countProblems(page, lang, run, file), []);
  const local = page.replace(`${run.passed.toLocaleString("en-US")} test executions passed`, "about 600 tests passed");
  assert.ok(countProblems(local, lang, run, file).some((p) => p.includes(`does not quote "${run.passed.toLocaleString("en-US")} test executions passed"`)));
});

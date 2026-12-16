import { test } from "node:test";
import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { REPO } from "../build/lib/util.mjs";
import { cellsOf } from "../build/lib/md.mjs";

const read = (rel) => readFileSync(join(REPO, rel), "utf8");

const FAILURE_PAGES = ["docs/FALHAS.md", "docs/en/FAILURES.md", "docs-public/content/en/failures.md", "docs-public/content/pt/failures.md"];
const STUDY_REQUIREMENTS = [["docs/REQUISITOS.md", "pt"], ["docs-site/translations/en/requisitos.md", "en"]];
const PUBLIC_REQUIREMENTS = [["docs-public/content/pt/requirements.md", "pt"], ["docs-public/content/en/requirements.md", "en"]];
const TOUR_LIMITS = ["docs-public/content/en/tour/9-scope-and-limits.md", "docs-public/content/pt/tour/9-scope-and-limits.md"];
const LABELS = { pt: ["Provado", "Simulado", "Medido", "Não provado"], en: ["Proven", "Simulated", "Measured", "Not proven"] };

export function tablesOf(text) {
  const lines = text.split("\n");
  const found = [];
  for (let i = 0; i < lines.length - 1; i++) {
    if (!/^\|.*\|$/.test(lines[i]) || !/^\|(\s*:?-+:?\s*\|)+$/.test(lines[i + 1])) continue;
    const head = cellsOf(lines[i]);
    const rows = [];
    let j = i + 2;
    while (j < lines.length && /^\|.*\|$/.test(lines[j])) rows.push(cellsOf(lines[j++]));
    found.push({ head, rows });
    i = j - 1;
  }
  return found;
}

const spans = (cell) => [...cell.matchAll(/`([^`]+)`/g)].map((m) => m[1]);
const declares = (source, method) => new RegExp(`\\b(?:Task|ValueTask|void)\\s+${method}\\s*\\(`).test(source);

export function failureRefs(text) {
  const refs = [];
  const problems = [];
  for (const table of tablesOf(text).filter((t) => /^(Failure|Falha)$/.test(t.head[0]))) {
    for (const row of table.rows) {
      let file = null;
      const names = [];
      for (const span of spans(row[row.length - 1])) {
        if (/^tests\/.+\.cs$/.test(span)) file = span;
        else if (file && /^\w+$/.test(span)) names.push(`${file}#${span}`);
      }
      if (!file || !names.length) problems.push(`"${row[0]}" names no test file and method`);
      refs.push(...names);
    }
  }
  return { refs, problems };
}

export function missingTests(refs, readSource = (file) => (existsSync(join(REPO, file)) ? read(file) : null)) {
  const missing = [];
  for (const ref of refs) {
    const [file, method] = ref.split("#");
    const source = readSource(file);
    if (source === null) missing.push(`${ref}: the file does not exist`);
    else if (!declares(source, method)) missing.push(`${ref}: no test method with that name`);
  }
  return missing;
}

const number = (cell) => Number(cell.replace(/[.,\s]/g, ""));

function evidenceOf(text, lang) {
  return tablesOf(text).filter((t) => t.head[t.head.length - 1] === (lang === "pt" ? "Evidência" : "Evidence")).map((t) => t.rows.map((r) => LABELS[lang].indexOf(r[r.length - 1])));
}

function totalsOf(text, lang) {
  const table = tablesOf(text).find((t) => t.head[0] === (lang === "pt" ? "Parte" : "Part"));
  assert.ok(table, "no totals table");
  assert.deepEqual(table.head.slice(2), LABELS[lang], "the totals table must list the four labels in order");
  return table.rows.map((r) => r.slice(1).map(number));
}

function runOf(text, lang) {
  const table = tablesOf(text).find((t) => t.head[0] === (lang === "pt" ? "Etapa do CI" : "CI step"));
  assert.ok(table, "no reference run table");
  return table.rows.map((r) => r.slice(1).map(number));
}

const sum = (rows, col) => rows.reduce((acc, r) => acc + r[col], 0);
const runId = (text) => /actions\/runs\/(\d+)/.exec(text)?.[1];

test("every test the failure matrix quotes exists under tests/ with that method name", () => {
  for (const page of FAILURE_PAGES) {
    const { refs, problems } = failureRefs(read(page));
    assert.deepEqual(problems, [], `${page}: rows without a test`);
    assert.ok(refs.length >= 40, `${page}: the matrix lost its rows`);
    assert.deepEqual(missingTests(refs), [], `${page}: quoted tests that do not exist`);
  }
});

test("the failure matrix quotes the same tests in the same order in both languages and both editions", () => {
  const [first, ...rest] = FAILURE_PAGES;
  const expected = failureRefs(read(first)).refs;
  for (const page of rest) assert.deepEqual(failureRefs(read(page)).refs, expected, `${page} drifted from ${first}`);
});

test("a renamed or deleted test is reported with the file and the method", () => {
  const refs = failureRefs(read(FAILURE_PAGES[0])).refs.slice(0, 2);
  const [file, method] = refs[0].split("#");
  const renamed = (f) => (f === file ? read(f).replace(new RegExp(`\\b${method}\\b`, "g"), `${method}_renamed`) : read(f));
  assert.deepEqual(missingTests(refs, renamed), [`${refs[0]}: no test method with that name`]);
  assert.deepEqual(missingTests([`${file}x#${method}`]), [`${file}x#${method}: the file does not exist`]);
  assert.deepEqual(failureRefs("| Falha | Resposta | Teste |\n|---|---|---|\n| Algo quebra | Nada | sem teste |\n").problems, ['"Algo quebra" names no test file and method']);
});

test("every requirement carries one evidence label, and both languages label each row alike", () => {
  const [pt, en] = STUDY_REQUIREMENTS.map(([file, lang]) => evidenceOf(read(file), lang));
  assert.equal(pt.length, 2, "one evidence column in the functional table and one in the non-functional table");
  for (const [lang, tables] of [["pt", pt], ["en", en]]) for (const rows of tables) assert.ok(!rows.includes(-1), `${lang}: a row has no known label`);
  assert.deepEqual(en, pt);
});

test("the totals by label add up to the labelled rows, in the study document and on the public page", () => {
  const labelled = evidenceOf(read(STUDY_REQUIREMENTS[0][0]), "pt").map((rows) => {
    const counts = [0, 0, 0, 0];
    for (const i of rows) counts[i] += 1;
    return [rows.length, ...counts];
  });
  const expected = [...labelled, labelled[0].map((v, i) => v + labelled[1][i])];
  for (const [file, lang] of [...STUDY_REQUIREMENTS, ...PUBLIC_REQUIREMENTS]) assert.deepEqual(totalsOf(read(file), lang), expected, `${file}: totals do not match the labels`);
});

test("the reference run adds up and reads the same wherever it is quoted", () => {
  const study = read(STUDY_REQUIREMENTS[0][0]);
  const id = runId(study);
  assert.ok(id, "the reference run needs a run number");
  const rows = runOf(study, "pt");
  const steps = rows.slice(0, -1);
  assert.deepEqual(rows[rows.length - 1], [0, 1, 2].map((c) => sum(steps, c)), "the Total row is not the sum of the steps");
  for (const [file, lang] of [...STUDY_REQUIREMENTS.slice(1), ...PUBLIC_REQUIREMENTS]) {
    const text = read(file);
    assert.equal(runId(text), id, `${file}: another run`);
    assert.deepEqual(runOf(text, lang), rows, `${file}: the run table differs`);
  }
  const [passed, skipped] = rows[rows.length - 1];
  const totals = totalsOf(study, "pt").at(-1);
  for (const file of TOUR_LIMITS) {
    const text = read(file);
    const numbers = (text.match(/\d[\d.,]*\d|\d/g) ?? []).map(number);
    assert.ok(text.includes(id), `${file}: does not name the reference run`);
    for (const n of [passed, skipped, ...totals]) assert.ok(numbers.includes(n), `${file}: does not quote ${n}`);
  }
});

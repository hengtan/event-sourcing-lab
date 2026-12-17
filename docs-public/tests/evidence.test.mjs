import { test } from "node:test";
import assert from "node:assert/strict";
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { basename, join } from "node:path";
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
const NEVER_IN_CI = /^Requires(?:Env|Debezium)|Alertmanager|Loki/;

export function testStatus(source, method) {
  if (!new RegExp(`\\b(?:Task|ValueTask|void)\\s+${method}\\s*\\(`).test(source)) return "missing";
  const declaration = new RegExp(`((?:\\[(?:[^\\[\\]]|\\[\\])*\\]\\s*)+)(?:(?:public|internal|private|static|async)\\s+)*(?:Task|ValueTask|void)\\s+${method}\\s*\\(`).exec(source);
  const attributes = [...(declaration?.[1] ?? "").matchAll(/\[(\w+)(?:\((.*?)\))?\]/gs)].map((m) => ({ name: m[1], args: m[0] }));
  const test = attributes.find((a) => /(?:Fact|Theory)$/.test(a.name));
  if (!test) return "not a test";
  if (/\bSkip\s*=/.test(test.args)) return "skipped";
  if (NEVER_IN_CI.test(test.name) || NEVER_IN_CI.test(test.args)) return "never runs in CI";
  return "ok";
}

const STATUS_MESSAGES = {
  missing: "no test method with that name",
  "not a test": "the method has no [Fact] or [Theory], so it is not a test",
  skipped: "the test is marked Skip",
  "never runs in CI": "the test needs keys or infrastructure the CI runner never has",
};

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
    else {
      const status = testStatus(source, method);
      if (status !== "ok") missing.push(`${ref}: ${STATUS_MESSAGES[status]}`);
    }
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

let testFiles = null;
function findTestFile(name) {
  if (!testFiles) {
    testFiles = new Map();
    const walk = (dir) => {
      for (const entry of readdirSync(join(REPO, dir), { withFileTypes: true })) {
        if (entry.isDirectory() && entry.name !== "bin" && entry.name !== "obj") walk(join(dir, entry.name));
        else if (entry.name.endsWith(".cs")) testFiles.set(basename(entry.name, ".cs"), join(dir, entry.name));
      }
    };
    walk("tests");
  }
  return testFiles.get(name.replace(/\.cs$/, "")) ?? null;
}

export function testsNamedIn(cell, find = findTestFile) {
  const found = [];
  const unknown = [];
  for (const span of spans(cell)) {
    if (/^(?:tests|clients)\/.+\.(?:cs|ts|tsx|mjs)$/.test(span)) (existsSync(join(REPO, span)) ? found : unknown).push(span);
    else if (/^[A-Z]\w*(?:Tests|Rules)(?:\.cs)?$/.test(span)) (find(span) ? found : unknown).push(span);
  }
  return { found, unknown };
}

const MEASURED = {
  pt: [/CARGA\.md/, /\bMedid[oa]:/, /\bna demo pública\b/i, /\bao vivo\b/, /\bà mão\b/],
  en: [/CARGA\.md/, /\bMeasured:/, /\bon the public demo\b/i, /\blive run\b|\bwatched live\b/, /\bby hand\b/],
};

export function labelProblems(text, lang) {
  const problems = [];
  const [proven, simulated] = LABELS[lang];
  for (const table of tablesOf(text).filter((t) => t.head[t.head.length - 1] === (lang === "pt" ? "Evidência" : "Evidence"))) {
    const claimColumns = table.head.length === 5 && table.head[2] !== (lang === "pt" ? "O que existe hoje, com fonte" : "What exists today, with source") ? [2, 3] : [2];
    for (const row of table.rows) {
      const label = row[row.length - 1];
      if (label !== proven && label !== simulated) continue;
      const claim = claimColumns.map((c) => row[c]).join(" ");
      const { found, unknown } = testsNamedIn(claim);
      if (!found.length) problems.push(`${lang} ${table.head[1]} ${row[0]}: labelled ${label} but names no test`);
      for (const name of unknown) problems.push(`${lang} ${table.head[1]} ${row[0]}: ${name} is not a file under tests/ or clients/`);
      const marker = MEASURED[lang].find((m) => m.test(claim));
      if (marker) problems.push(`${lang} ${table.head[1]} ${row[0]}: labelled ${label} but rests on a recorded run (${marker})`);
    }
  }
  return problems;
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

test("a row labelled proven or simulated names a test that exists and rests on no recorded run", () => {
  for (const [file, lang] of STUDY_REQUIREMENTS) assert.deepEqual(labelProblems(read(file), lang), [], file);
});

test("a demoted, skipped or never run test and a proven row that leans on a measurement are both caught", () => {
  const method = (attributes, name = "Some_test") => `${attributes}\n    public async Task ${name}()\n    {\n    }\n`;
  assert.equal(testStatus(method("[Fact]"), "Some_test"), "ok");
  assert.equal(testStatus(method("[Theory]\n    [InlineData(new[] { 1 })]"), "Some_test"), "ok");
  assert.equal(testStatus(method("[RequiresInfraFact(2113, 27017)]"), "Some_test"), "ok");
  assert.equal(testStatus(method(""), "Some_test"), "not a test");
  assert.equal(testStatus(method("[Fact]") + method("", "Helper"), "Helper"), "not a test");
  assert.equal(testStatus(method('[Fact(Skip = "flaky")]'), "Some_test"), "skipped");
  assert.equal(testStatus(method('[RequiresEnvFact("SOME_KEY")]'), "Some_test"), "never runs in CI");
  assert.equal(testStatus(method("[RequiresInfraFact(LokiPort, IdentityPort)]"), "Some_test"), "never runs in CI");
  assert.equal(testStatus(method("[Fact]"), "Other_test"), "missing");
  const nfr = (cell, label) => `| # | Tema | O que existe hoje, com fonte | Evolução | Evidência |\n|---|---|---|---|---|\n| 1 | Algo | ${cell} | Depois | ${label} |\n`;
  assert.deepEqual(labelProblems(nfr("Cota exata (`TenantQuotaTests`)", "Provado"), "pt"), []);
  assert.deepEqual(labelProblems(nfr("Medido: 598 de 600 ([CARGA.md](CARGA.md)), `TenantQuotaTests`", "Provado"), "pt").length, 1);
  assert.deepEqual(labelProblems(nfr("Sem teste nenhum", "Provado"), "pt"), ["pt Tema 1: labelled Provado but names no test"]);
  assert.deepEqual(labelProblems(nfr("`NoSuchThingTests`", "Provado"), "pt").length, 2);
  assert.deepEqual(labelProblems(nfr("Medido: 598 de 600", "Medido"), "pt"), []);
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
    const lang = file.includes("/pt/") ? "pt" : "en";
    const format = (n) => n.toLocaleString(lang === "pt" ? "pt-BR" : "en-US");
    assert.ok(text.includes(id), `${file}: does not name the reference run`);
    assert.ok(text.includes(`${format(passed)} ${lang === "pt" ? "execuções de teste passaram" : "test executions passed"}`), `${file}: does not quote ${passed} passed`);
    assert.ok(text.includes(`${format(skipped)} ${lang === "pt" ? "foram puladas" : "were skipped"}`), `${file}: does not quote ${skipped} skipped`);
    const words = lang === "pt" ? ["provados", "simulados", "medidos", "não provados"] : ["proven", "simulated", "measured", "not proven"];
    totals.slice(1).forEach((n, i) => assert.ok(new RegExp(`(?<![\\d.,])${n} ${words[i]}\\b`).test(text), `${file}: does not say ${n} ${words[i]}`));
  }
});

import { test } from "node:test";
import assert from "node:assert/strict";
import { existsSync, readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { REPO, demoUrl } from "../build/lib/util.mjs";

const EDITIONS = {
  en: {
    readme: "README.md",
    twin: "README.pt-BR.md",
    docs: `${demoUrl}/docs/`,
    matrix: "docs/en/PROOF-MATRIX.md",
    index: "docs/en/README.md",
    quickStart: "#quick-start",
    statuses: ["Proven", "Simulated", "Not proven"],
    matrixHeading: "## The matrix",
    summaryHeading: "## What is proven",
    words: 1300,
  },
  pt: {
    readme: "README.pt-BR.md",
    twin: "README.md",
    docs: `${demoUrl}/docs/pt/`,
    matrix: "docs/MATRIZ-DE-PROVA.md",
    index: "docs/README.md",
    quickStart: "#comece-rápido",
    statuses: ["Provado", "Simulado", "Não provado"],
    matrixHeading: "## A matriz",
    summaryHeading: "## O que está provado",
    words: 1450,
  },
};

const BUDGET = { lines: 120, heroLines: 26 };

const read = (path) => readFileSync(join(REPO, path), "utf8");
const lines = (text) => text.replace(/\n$/, "").split("\n");
const words = (text) => text.split(/\s+/).filter(Boolean).length;
const hero = (text) => text.slice(0, text.indexOf("\n## "));
const withoutFences = (text) => text.replace(/^```[\s\S]*?^```$/gm, "");
const slug = (heading) => heading.trim().toLowerCase().replace(/[^\p{L}\p{N}\s_-]/gu, "").replace(/\s/g, "-");
const anchors = (text) => new Set([...withoutFences(text).matchAll(/^#{1,6}\s+(.+)$/gm)].map((m) => slug(m[1])));

function targets(text) {
  const body = withoutFences(text);
  const markdown = [...body.matchAll(/\]\(([^)\s]+)\)/g)].map((m) => m[1]);
  const html = [...body.matchAll(/\b(?:href|src|srcset)="([^"]+)"/g)].map((m) => m[1]);
  return [...markdown, ...html];
}

function brokenLinks(path) {
  const text = read(path);
  const broken = [];
  for (const target of targets(text)) {
    if (/^(https?:|mailto:)/.test(target)) continue;
    const [file, fragment] = decodeURI(target).split("#");
    if (!file) {
      if (!anchors(text).has(fragment)) broken.push(`${path}: no heading for ${target}`);
      continue;
    }
    const resolved = join(dirname(path), file);
    if (!existsSync(join(REPO, resolved))) {
      broken.push(`${path}: ${target} does not exist`);
      continue;
    }
    if (fragment && resolved.endsWith(".md") && !anchors(read(resolved)).has(fragment)) broken.push(`${path}: ${resolved} has no heading for #${fragment}`);
  }
  return broken;
}

function section(text, heading) {
  const start = text.indexOf(`\n${heading}\n`);
  assert.notEqual(start, -1, `the heading "${heading}" is missing`);
  const rest = text.slice(start + heading.length + 2);
  const end = rest.indexOf("\n## ");
  return end === -1 ? rest : rest.slice(0, end);
}

function tableRows(text) {
  const rows = lines(text).filter((line) => line.startsWith("|"));
  return rows.slice(2).map((row) => row.replace(/^\|/, "").replace(/\|\s*$/, "").split(/(?<!\\)\|/).map((cell) => cell.trim()));
}

for (const [language, edition] of Object.entries(EDITIONS)) {
  test(`${edition.readme} stays within its budget of lines and words`, () => {
    const text = read(edition.readme);
    assert.ok(lines(text).length <= BUDGET.lines, `${edition.readme} has ${lines(text).length} lines, the budget is ${BUDGET.lines}: move the long material to docs/ and link it from ${edition.index}`);
    assert.ok(words(text) <= edition.words, `${edition.readme} has ${words(text)} words, the budget is ${edition.words}: move the long material to docs/ and link it from ${edition.index}`);
  });

  test(`${edition.readme} opens with the live product before any section`, () => {
    const top = hero(read(edition.readme));
    assert.ok(lines(top).length <= BUDGET.heroLines, `the part of ${edition.readme} above the first section has ${lines(top).length} lines, the budget is ${BUDGET.heroLines}`);
    const links = targets(top);
    for (const [what, target] of [["the live demo", demoUrl], ["the docs portal", edition.docs], ["the quick start", edition.quickStart], ["the proof matrix", edition.matrix], ["the other language", edition.twin]]) {
      assert.ok(links.includes(target), `${edition.readme} must link ${what} (${target}) above its first section`);
    }
    const picture = /<picture>[\s\S]*?<\/picture>/.exec(top);
    assert.ok(picture, `${edition.readme} must show the console in a <picture> above its first section`);
    assert.match(picture[0], /<source media="\(prefers-color-scheme: dark\)" srcset="[^"]+-dark\.png">/, "the picture needs a dark variant");
    assert.match(picture[0], /<img src="[^"]+-light\.png" alt="[^"]{20,}"/, "the picture needs a light variant with a real description");
  });

  test(`${edition.readme} sums the proof matrix up in three rows and links the full one`, () => {
    const summary = section(read(edition.readme), edition.summaryHeading);
    const rows = tableRows(summary);
    assert.deepEqual(rows.map((row) => row.length), [2, 2, 2], "the summary is one row per status, with two cells each");
    rows.forEach((row, i) => {
      assert.ok(row[0].startsWith(edition.statuses[i]), `row ${i + 1} of the summary must be "${edition.statuses[i]}", found "${row[0]}"`);
      assert.ok(row[1].length > 40, `the "${edition.statuses[i]}" row says nothing`);
    });
    assert.ok(targets(summary).includes(edition.matrix), `the summary must link ${edition.matrix}`);
  });

  test(`every make target ${edition.readme} tells the reader to run exists`, () => {
    const makefile = read("Makefile");
    const named = [...new Set([...read(edition.readme).matchAll(/\bmake ([a-z][a-z0-9-]*)/g)].map((m) => m[1]))];
    assert.ok(named.includes("init"), `${edition.readme} must start the quick start with make init`);
    const missing = named.filter((target) => !new RegExp(`^${target}:`, "m").test(makefile));
    assert.deepEqual(missing, [], `${edition.readme} names make targets the Makefile does not have`);
  });

  test(`every relative link and anchor resolves in ${edition.readme}, ${edition.index} and ${edition.matrix}`, () => {
    const broken = [edition.readme, edition.index, edition.matrix].flatMap(brokenLinks);
    assert.deepEqual(broken, []);
  });

  test(`${edition.index} is one click from ${edition.readme} and links the matrix and the other language`, () => {
    assert.ok(targets(read(edition.readme)).includes(edition.index), `${edition.readme} must link ${edition.index}`);
    const other = EDITIONS[language === "en" ? "pt" : "en"];
    const resolved = targets(read(edition.index)).filter((target) => !/^(https?:|mailto:|#)/.test(target)).map((target) => join(dirname(edition.index), target.split("#")[0]));
    assert.ok(resolved.includes(edition.matrix), `${edition.index} must link ${edition.matrix}`);
    assert.ok(resolved.includes(other.index), `${edition.index} must link ${other.index}`);
  });
}

test("the two READMEs have the same shape", () => {
  const shape = (path) => {
    const text = read(path);
    return {
      sections: (text.match(/^## /gm) ?? []).length,
      folded: (text.match(/^<details>$/gm) ?? []).length,
      guarantees: lines(section(text, text.match(/^## .+$/m)[0])).filter((line) => line.startsWith("- ")).length,
      commands: (/```bash\n([\s\S]*?)```/.exec(text)?.[1] ?? "").split("\n").filter(Boolean).map((line) => line.split("#")[0].trim()),
      layout: ([...text.matchAll(/^```(\w*)\n([\s\S]*?)^```$/gm)].find((block) => block[1] === "")?.[2] ?? "").split("\n").filter(Boolean).map((line) => line.split(/\s{2,}/).slice(0, -1).join(" ")),
    };
  };
  assert.deepEqual(shape(EDITIONS.pt.readme), shape(EDITIONS.en.readme));
});

function facts(cell) {
  const plain = cell.replace(/\[([^\]]*)\]\([^)]*\)/g, "$1").replace(/`[^`]*`/g, "code");
  return {
    sentences: plain.split(/\.\s+(?=\p{Lu})/u).filter(Boolean).length,
    links: (cell.match(/\]\(/g) ?? []).length,
    code: (cell.match(/`[^`]*`/g) ?? []).sort(),
    numbers: (plain.match(/\d{2,}/g) ?? []).sort(),
  };
}

test("the proof matrix has the same areas, with the same cells filled, in both languages", () => {
  const cells = (edition) => tableRows(section(read(edition.matrix), edition.matrixHeading));
  const en = cells(EDITIONS.en);
  const pt = cells(EDITIONS.pt);
  assert.ok(en.length >= 10, `the matrix in ${EDITIONS.en.matrix} lost its rows`);
  assert.equal(pt.length, en.length, "the matrix must have the same number of rows in both languages");
  for (const rows of [en, pt]) rows.forEach((row) => assert.equal(row.length, 4, `the row "${row[0]}" must have an area and three status cells`));
  const filled = (rows) => rows.map((row) => row.map((cell) => (cell === "" ? "empty" : "filled")).join(" "));
  assert.deepEqual(filled(pt), filled(en), "a cell that is empty in one language must be empty in the other, row by row");
  const columns = ["area", ...EDITIONS.en.statuses];
  en.forEach((row, i) => row.forEach((cell, j) => {
    if (j === 0) return;
    assert.deepEqual(facts(pt[i][j]), facts(cell), `the "${columns[j]}" cell of "${row[0]}" says something in one language that the other leaves out: sentences, links, code and numbers must match`);
  }));
});

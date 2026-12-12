import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { renderAll, sources } from "../build.mjs";
import { languages, localize } from "../lib/i18n.mjs";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../../..");
const icons = path.join(root, "tools/docs-visual/icones");

test("rendering twice gives identical SVG", () => {
  const a = renderAll();
  const b = renderAll();
  assert.deepEqual(a, b);
});

test("committed SVGs match a fresh render", () => {
  for (const { name, svg } of renderAll()) {
    const file = path.join(root, "docs/diagramas", `${name}.svg`);
    assert.equal(fs.readFileSync(file, "utf8"), svg, `${name}.svg is stale, run make docs-visual`);
  }
});

test("no long dash in diagrams, icons or generated files", () => {
  const files = [
    ...fs.readdirSync(icons).map((f) => path.join(icons, f)),
    ...renderAll().map(({ name }) => path.join(root, "docs/diagramas", `${name}.svg`)),
    ...fs.readdirSync(path.join(root, "docs/diagramas/fontes")).map((f) => path.join(root, "docs/diagramas/fontes", f)),
  ];
  for (const f of files) assert.ok(!/[\u2014\u2013]/.test(fs.readFileSync(f, "utf8")), `${f} has a long dash`);
});

test("every icon referenced by a diagram exists", () => {
  const have = new Set(fs.readdirSync(icons).map((f) => f.replace(/\.svg$/, "")));
  const dir = path.join(root, "docs/diagramas/fontes");
  for (const f of fs.readdirSync(dir)) {
    const text = fs.readFileSync(path.join(dir, f), "utf8");
    for (const m of text.matchAll(/"icon":\s*"([^"]+)"/g)) assert.ok(have.has(m[1]), `${f}: unknown icon ${m[1]}`);
  }
});

test("SVGs carry a title and a description", () => {
  for (const { name, svg } of renderAll()) {
    assert.match(svg, /<title[^>]*>/, name);
    assert.match(svg, /<desc[^>]*>/, name);
  }
});

test("every source is rendered in English and in Portuguese", () => {
  const names = new Set(renderAll().map((r) => r.name));
  for (const { name } of sources()) {
    for (const lang of languages) assert.ok(names.has(lang === "en" ? name : `${name}.${lang}`), `${name} has no ${lang} version`);
  }
});

test("Portuguese files exist as svg and png and differ from English", () => {
  const all = renderAll();
  for (const { name, base, lang, svg } of all.filter((r) => r.lang === "pt")) {
    assert.ok(fs.existsSync(path.join(root, "docs/diagramas", `${name}.svg`)), `${name}.svg is missing`);
    assert.ok(fs.existsSync(path.join(root, "docs/imagens/diagramas", `${name}.png`)), `${name}.png is missing`);
    assert.match(svg, /xml:lang="pt-BR"/, name);
    assert.notEqual(svg, all.find((r) => r.name === base).svg, `${name} equals the English version`);
  }
});

test("a missing Portuguese text fails the build", () => {
  const d = { title: "A", subtitle: "B", pt: { A: "a" } };
  assert.throws(() => localize(d, "pt", "x"), /no Portuguese text for subtitle "B"/);
});

test("a stale Portuguese entry fails the build", () => {
  const d = { title: "A", pt: { A: "a", Gone: "b" } };
  assert.throws(() => localize(d, "pt", "x"), /match no text/);
});

test("code text may stay as is, descriptive text must be translated", () => {
  const d = { title: "A", nodes: [{ title: "A", code: "GET /x", detail: "B" }], pt: { A: "a", B: "b" } };
  const out = localize(d, "pt", "x");
  assert.equal(out.nodes[0].code, "GET /x");
  assert.equal(out.nodes[0].detail, "b");
});

test("Portuguese text has no stray English function words in titles", () => {
  for (const { name, svg } of renderAll().filter((r) => r.lang === "pt")) {
    const title = /<title[^>]*>(.*?)<\/title>/.exec(svg)[1];
    assert.ok(!/\b(the|and|with)\b/i.test(title), `${name} title looks English: ${title}`);
  }
});

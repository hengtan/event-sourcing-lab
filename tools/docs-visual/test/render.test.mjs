import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { renderAll } from "../build.mjs";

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

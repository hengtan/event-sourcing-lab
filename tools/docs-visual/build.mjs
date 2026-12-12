import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import crypto from "node:crypto";
import { fileURLToPath } from "node:url";
import { renderArchitecture } from "./lib/architecture.mjs";
import { renderSequence } from "./lib/sequence.mjs";
import { renderCatalog } from "./lib/catalog.mjs";
import { renderFlow } from "./lib/flow.mjs";
import { renderMatrix } from "./lib/matrix.mjs";
import { languages, localize, untranslatedCode } from "./lib/i18n.mjs";
import { loadIcons } from "./lib/draw.mjs";
import { lint, screenshot } from "./lib/chrome.mjs";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const dirs = {
  src: path.join(root, "docs/diagramas/fontes"),
  svg: path.join(root, "docs/diagramas"),
  png: path.join(root, "docs/imagens/diagramas"),
  hashes: path.join(root, "docs/diagramas/hashes.json"),
};
const renderers = { architecture: renderArchitecture, sequence: renderSequence, catalog: renderCatalog, flow: renderFlow, matrix: renderMatrix };
const sha = (s) => crypto.createHash("sha256").update(s).digest("hex");
const forbidden = /[\u2014\u2013]/;

export function sources() {
  return fs.readdirSync(dirs.src).filter((f) => f.endsWith(".json")).sort().map((f) => {
    const raw = fs.readFileSync(path.join(dirs.src, f), "utf8");
    const d = JSON.parse(raw);
    d.id = d.id ?? f.replace(/\.json$/, "");
    return { name: d.id, raw, d };
  });
}

export function outputName(name, lang) {
  return lang === "en" ? name : `${name}.${lang}`;
}

export function renderAll() {
  const out = [];
  for (const { name, raw, d } of sources()) {
    if (forbidden.test(raw)) throw new Error(`${name}.json contains a long dash`);
    const render = renderers[d.type];
    if (!render) throw new Error(`${name}: unknown type "${d.type}"`);
    for (const lang of languages) {
      const id = outputName(name, lang);
      const known = d.type === "catalog" ? Object.values(loadIcons()).map((i) => i.title) : [];
      const view = localize({ ...d, id }, lang, id, known);
      const svg = render(view);
      if (forbidden.test(svg)) throw new Error(`${id}.svg contains a long dash`);
      if (/href="(?!#)/.test(svg) || /url\((?!#)/.test(svg)) throw new Error(`${id}.svg references an external resource`);
      out.push({ name: id, base: name, lang, svg });
    }
  }
  return out;
}

export function untranslated() {
  return sources().map(({ name, d }) => ({ name, codes: untranslatedCode(d) })).filter((x) => x.codes.length);
}

const only = (list, names) => (names.length ? list.filter((x) => names.includes(x.name) || names.includes(x.base)) : list);

function writeSvgs(names) {
  const list = only(renderAll(), names);
  for (const { name, svg } of list) fs.writeFileSync(path.join(dirs.svg, `${name}.svg`), svg);
  return list;
}

async function writePngs(names) {
  const list = writeSvgs(names);
  fs.mkdirSync(dirs.png, { recursive: true });
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), "docs-visual-run-"));
  const hashes = fs.existsSync(dirs.hashes) ? JSON.parse(fs.readFileSync(dirs.hashes, "utf8")) : {};
  let failed = false;
  for (const { name, svg } of list) {
    const issues = await lint(svg, tmp);
    if (issues.length) {
      failed = true;
      console.error(`${name}: ${issues.length} issue(s)\n  ${issues.join("\n  ")}`);
    }
    const size = await screenshot(svg, path.join(dirs.png, `${name}.png`), tmp);
    hashes[name] = sha(svg);
    console.log(`${name}.png ${size.w}x${size.h}`);
  }
  fs.rmSync(tmp, { recursive: true, force: true });
  const sorted = Object.fromEntries(Object.entries(hashes).sort(([a], [b]) => a.localeCompare(b)));
  fs.writeFileSync(dirs.hashes, JSON.stringify(sorted, null, 2) + "\n");
  if (failed) process.exitCode = 1;
}

function check() {
  const problems = [];
  const hashes = fs.existsSync(dirs.hashes) ? JSON.parse(fs.readFileSync(dirs.hashes, "utf8")) : {};
  const all = renderAll();
  for (const { name, svg } of all) {
    const file = path.join(dirs.svg, `${name}.svg`);
    if (!fs.existsSync(file)) problems.push(`${name}.svg is missing`);
    else if (fs.readFileSync(file, "utf8") !== svg) problems.push(`${name}.svg is stale, run make docs-visual`);
    if (!fs.existsSync(path.join(dirs.png, `${name}.png`))) problems.push(`${name}.png is missing`);
    else if (hashes[name] !== sha(svg)) problems.push(`${name}.png was not rendered from the current svg, run make docs-visual`);
  }
  const known = new Set(all.map((s) => s.name));
  for (const f of fs.readdirSync(dirs.svg).filter((x) => x.endsWith(".svg"))) {
    if (!known.has(f.replace(/\.svg$/, ""))) problems.push(`${f} has no source json`);
  }
  for (const f of fs.readdirSync(dirs.png).filter((x) => x.endsWith(".png"))) {
    if (!known.has(f.replace(/\.png$/, ""))) problems.push(`${f} has no source json`);
  }
  if (problems.length) {
    console.error(problems.join("\n"));
    process.exit(1);
  }
  console.log(`docs-visual: ${known.size} images up to date (${known.size / languages.length} diagrams, ${languages.join(" and ")})`);
}

const [cmd = "all", ...names] = process.argv.slice(2);
if (process.argv[1] === fileURLToPath(import.meta.url)) {
  if (cmd === "svg") writeSvgs(names);
  else if (cmd === "check") check();
  else if (cmd === "untranslated") for (const { name, codes } of untranslated()) console.log(`${name}\n  ${codes.join("\n  ")}`);
  else if (cmd === "png" || cmd === "all") await writePngs(names);
  else {
    console.error("usage: build.mjs [all|svg|png|check] [name...]");
    process.exit(2);
  }
}

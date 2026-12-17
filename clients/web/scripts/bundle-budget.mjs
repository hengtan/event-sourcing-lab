import { mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { gzipSync } from "node:zlib";

const ENTRY = "index.html";

/**
 * Splits the build into the initial JS, which every visitor downloads, the sign-in page included (the entry chunk and every chunk
 * it imports statically, which Vite also lists as modulepreload), and what each screen behind sign-in adds when it opens: its own
 * chunk and every shared chunk it imports statically that the initial JS does not already hold. A signed-in visitor who lands on
 * a screen downloads both before that screen paints. Reads the Vite manifest, so the split is the bundler's own graph, not a guess
 * from file names.
 */
export function measure(dist) {
  const manifest = JSON.parse(readFileSync(join(dist, ".vite", "manifest.json"), "utf8"));
  const entry = manifest[ENTRY];
  if (!entry?.isEntry) throw new Error(`${dist}: the manifest has no ${ENTRY} entry; build with --manifest`);

  const initial = new Set();
  const visit = (key) => {
    const chunk = manifest[key];
    if (!chunk || initial.has(chunk.file)) return;
    initial.add(chunk.file);
    for (const next of chunk.imports ?? []) visit(next);
  };
  visit(ENTRY);

  const sizes = (file) => {
    const bytes = readFileSync(join(dist, file));
    return { file, bytes: bytes.length, gzipBytes: gzipSync(bytes, { level: 9 }).length };
  };
  const chunks = new Map();
  for (const chunk of Object.values(manifest)) {
    if (!chunk.file.endsWith(".js") || chunks.has(chunk.file)) continue;
    chunks.set(chunk.file, { ...sizes(chunk.file), initial: initial.has(chunk.file), source: chunk.isDynamicEntry || chunk.isEntry ? chunk.src : undefined });
  }
  const list = [...chunks.values()].sort((a, b) => Number(b.initial) - Number(a.initial) || b.bytes - a.bytes || a.file.localeCompare(b.file));
  const total = (items) => items.reduce((sum, c) => ({ bytes: sum.bytes + c.bytes, gzipBytes: sum.gzipBytes + c.gzipBytes }), { bytes: 0, gzipBytes: 0 });
  const onDemand = Object.values(manifest)
    .filter((c) => c.isDynamicEntry && c.src)
    .map((c) => ({ source: c.src, file: c.file }))
    .sort((a, b) => a.source.localeCompare(b.source));
  const css = (entry.css ?? []).map(sizes);
  const initialJs = { ...total(list.filter((c) => c.initial)), files: list.filter((c) => c.initial).map((c) => c.file) };

  const screens = Object.entries(manifest)
    .filter(([, c]) => c.isDynamicEntry && c.src)
    .map(([key, c]) => {
      const adds = new Set();
      const walk = (next) => {
        const chunk = manifest[next];
        if (!chunk || initial.has(chunk.file) || adds.has(chunk.file)) return;
        adds.add(chunk.file);
        for (const more of chunk.imports ?? []) walk(more);
      };
      walk(key);
      const files = [...adds].sort();
      const added = total(files.map((f) => chunks.get(f) ?? sizes(f)));
      return { source: c.src, file: c.file, files, ...added, firstLoad: { bytes: initialJs.bytes + added.bytes, gzipBytes: initialJs.gzipBytes + added.gzipBytes } };
    })
    .sort((a, b) => a.source.localeCompare(b.source));

  return {
    initialJs,
    allJs: total(list),
    initialCss: { ...total(css), files: css.map((c) => c.file) },
    chunks: list,
    onDemand,
    screens,
  };
}

/**
 * Every way the build breaks the budget, as sentences; an empty list means it fits. Each screen listed under `screens` must keep a
 * chunk of its own outside the initial JS, and what it adds on top of the initial JS must fit its own limits. A module the build
 * loads on demand that `screens` does not list fails too, so a new screen cannot ship without a cap of its own.
 */
export function check(report, budget) {
  const problems = [];
  const { maxBytes, maxGzipBytes } = budget.initialJs;
  if (report.initialJs.bytes > maxBytes) problems.push(`initial JS is ${report.initialJs.bytes} bytes, over the budget of ${maxBytes}`);
  if (report.initialJs.gzipBytes > maxGzipBytes) problems.push(`initial JS is ${report.initialJs.gzipBytes} bytes gzipped, over the budget of ${maxGzipBytes}`);
  const lazy = new Map(report.screens.map((s) => [s.source, s]));
  for (const [source, limit] of Object.entries(budget.screens ?? {})) {
    const screen = lazy.get(source);
    if (!screen) problems.push(`${source} should load on demand, but the build has no chunk of its own for it`);
    else if (report.initialJs.files.includes(screen.file)) problems.push(`${source} should load on demand, but its chunk ${screen.file} is part of the initial JS`);
    else {
      if (screen.bytes > limit.maxBytes) problems.push(`${source} adds ${screen.bytes} bytes to the initial JS, over its budget of ${limit.maxBytes}`);
      if (screen.gzipBytes > limit.maxGzipBytes) problems.push(`${source} adds ${screen.gzipBytes} bytes gzipped to the initial JS, over its budget of ${limit.maxGzipBytes}`);
    }
  }
  for (const screen of report.screens) {
    if (!(budget.screens && Object.hasOwn(budget.screens, screen.source))) problems.push(`${screen.source} loads on demand but has no budget of its own in bundle-budget.json`);
  }
  return problems;
}

const kb = (n) => `${(n / 1024).toFixed(1)} KB`;
const share = (used, max) => `${((used / max) * 100).toFixed(1)}%`;

export function markdown(report, budget, problems, title = "Console bundle") {
  const { initialJs } = report;
  const { maxBytes, maxGzipBytes } = budget.initialJs;
  const lines = [
    `## ${title}`,
    "",
    problems.length === 0 ? "The initial JS fits the budget." : `The build breaks the budget:\n\n${problems.map((p) => `- ${p}`).join("\n")}`,
    "",
    "| Measure | Bytes | Gzip |",
    "|---|---:|---:|",
    `| Initial JS (${initialJs.files.length} file${initialJs.files.length === 1 ? "" : "s"}) | ${initialJs.bytes} (${kb(initialJs.bytes)}) | ${initialJs.gzipBytes} (${kb(initialJs.gzipBytes)}) |`,
    `| Budget | ${maxBytes} (${share(initialJs.bytes, maxBytes)} used) | ${maxGzipBytes} (${share(initialJs.gzipBytes, maxGzipBytes)} used) |`,
    `| All JS, initial and on demand | ${report.allJs.bytes} | ${report.allJs.gzipBytes} |`,
    `| Initial CSS | ${report.initialCss.bytes} | ${report.initialCss.gzipBytes} |`,
    "",
    "What each screen behind sign-in adds to the initial JS, and what a signed-in visitor who lands on it downloads before it paints:",
    "",
    "| Screen | Adds | Gzip | Budget | First load | First load gzip |",
    "|---|---:|---:|---:|---:|---:|",
    ...report.screens.map((s) => {
      const limit = budget.screens?.[s.source];
      const cap = limit ? `${limit.maxBytes} (${share(s.bytes, limit.maxBytes)} used)` : "none";
      return `| \`${s.source}\` | ${s.bytes} in ${s.files.length} file${s.files.length === 1 ? "" : "s"} | ${s.gzipBytes} | ${cap} | ${s.firstLoad.bytes} (${kb(s.firstLoad.bytes)}) | ${s.firstLoad.gzipBytes} |`;
    }),
    "",
    "| Chunk | Loaded | Source | Bytes | Gzip |",
    "|---|---|---|---:|---:|",
    ...report.chunks.map((c) => `| \`${c.file}\` | ${c.initial ? "initial" : "on demand"} | ${c.source ? `\`${c.source}\`` : "shared"} | ${c.bytes} | ${c.gzipBytes} |`),
    "",
  ];
  return lines.join("\n");
}

export function run({ dist, budgetFile, out, title }) {
  const budget = JSON.parse(readFileSync(budgetFile, "utf8"));
  const report = measure(dist);
  const problems = check(report, budget);
  mkdirSync(out, { recursive: true });
  writeFileSync(join(out, "report.json"), `${JSON.stringify({ budget, ...report, problems }, null, 2)}\n`);
  const text = markdown(report, budget, problems, title);
  writeFileSync(join(out, "report.md"), text);
  return { report, problems, text };
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
  const [dist = join(root, "bundle-report", "dist"), out = join(root, "bundle-report")] = process.argv.slice(2);
  const { problems, text } = run({ dist: resolve(dist), budgetFile: join(root, "bundle-budget.json"), out: resolve(out), title: process.env.BUNDLE_TITLE });
  process.stdout.write(`${text}\n`);
  if (process.env.GITHUB_STEP_SUMMARY) writeFileSync(process.env.GITHUB_STEP_SUMMARY, `${text}\n`, { flag: "a" });
  if (problems.length > 0) process.exit(1);
}

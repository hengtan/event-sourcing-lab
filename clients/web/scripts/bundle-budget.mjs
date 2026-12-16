import { mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { gzipSync } from "node:zlib";

const ENTRY = "index.html";

/**
 * Splits the build into what the browser downloads before the first screen can paint (the entry chunk and every chunk it imports
 * statically, which Vite also lists as modulepreload) and what it fetches only when a screen asks for it. Reads the Vite manifest,
 * so the split is the bundler's own graph, not a guess from file names.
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

  return {
    initialJs: { ...total(list.filter((c) => c.initial)), files: list.filter((c) => c.initial).map((c) => c.file) },
    allJs: total(list),
    initialCss: { ...total(css), files: css.map((c) => c.file) },
    chunks: list,
    onDemand,
  };
}

/** Every way the build breaks the budget, as sentences; an empty list means it fits. */
export function check(report, budget) {
  const problems = [];
  const { maxBytes, maxGzipBytes } = budget.initialJs;
  if (report.initialJs.bytes > maxBytes) problems.push(`initial JS is ${report.initialJs.bytes} bytes, over the budget of ${maxBytes}`);
  if (report.initialJs.gzipBytes > maxGzipBytes) problems.push(`initial JS is ${report.initialJs.gzipBytes} bytes gzipped, over the budget of ${maxGzipBytes}`);
  const lazy = new Map(report.onDemand.map((d) => [d.source, d.file]));
  for (const source of budget.onDemand ?? []) {
    const file = lazy.get(source);
    if (!file) problems.push(`${source} should load on demand, but the build has no chunk of its own for it`);
    else if (report.initialJs.files.includes(file)) problems.push(`${source} should load on demand, but its chunk ${file} is part of the initial JS`);
  }
  return problems;
}

const kb = (n) => `${(n / 1024).toFixed(1)} KB`;
const share = (used, max) => `${((used / max) * 100).toFixed(1)}%`;

export function markdown(report, budget, problems) {
  const { initialJs } = report;
  const { maxBytes, maxGzipBytes } = budget.initialJs;
  const lines = [
    "## Console bundle",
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
    "| Chunk | Loaded | Source | Bytes | Gzip |",
    "|---|---|---|---:|---:|",
    ...report.chunks.map((c) => `| \`${c.file}\` | ${c.initial ? "initial" : "on demand"} | ${c.source ? `\`${c.source}\`` : "shared"} | ${c.bytes} | ${c.gzipBytes} |`),
    "",
  ];
  return lines.join("\n");
}

export function run({ dist, budgetFile, out }) {
  const budget = JSON.parse(readFileSync(budgetFile, "utf8"));
  const report = measure(dist);
  const problems = check(report, budget);
  mkdirSync(out, { recursive: true });
  writeFileSync(join(out, "report.json"), `${JSON.stringify({ budget, ...report, problems }, null, 2)}\n`);
  const text = markdown(report, budget, problems);
  writeFileSync(join(out, "report.md"), text);
  return { report, problems, text };
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
  const [dist = join(root, "bundle-report", "dist")] = process.argv.slice(2);
  const { problems, text } = run({ dist: resolve(dist), budgetFile: join(root, "bundle-budget.json"), out: join(root, "bundle-report") });
  process.stdout.write(`${text}\n`);
  if (process.env.GITHUB_STEP_SUMMARY) writeFileSync(process.env.GITHUB_STEP_SUMMARY, `${text}\n`, { flag: "a" });
  if (problems.length > 0) process.exit(1);
}

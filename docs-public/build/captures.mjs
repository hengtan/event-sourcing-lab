import { createHash } from "node:crypto";
import { existsSync, readFileSync, readdirSync, statSync, writeFileSync } from "node:fs";
import { dirname, join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import { REPO } from "./lib/util.mjs";

export const CAPTURE_DIR = "docs/imagens/console";
export const CAPTURE_LOCK = `${CAPTURE_DIR}/captures.lock.json`;
export const CAPTURE_IDS = ["account", "transfer-completed", "transfer-compensated"];
export const CAPTURE_LOCALES = ["en", "pt"];
export const CAPTURE_THEMES = ["light", "dark"];

const APP = "clients/web/src/App.tsx";
const SCREENS = "clients/web/src/screens.ts";
const screen = (f) => `clients/web/src/features/${f}.tsx`;

/**
 * Where the fingerprint starts. A deep root contributes itself and everything it imports, followed to the end, so a
 * new import anywhere on a captured screen is fingerprinted without anyone listing it. main.tsx and App.tsx are deep
 * because the shell they draw (topbar, search, navigation, theme) sits around every capture, and App.tsx reaches every
 * screen through the on demand imports in screens.ts. The only imports left out are the ones in `offScreen`: the
 * screens of routes the captures never open, each named on purpose, and a name
 * that its file no longer imports fails the check. A shallow root contributes itself and only the stylesheets it
 * imports.
 */
export const CAPTURE_ROOTS = {
  deep: [
    "clients/web/e2e-captures/console.capture.ts",
    "clients/web/src/main.tsx",
    APP,
    "clients/web/src/layout/AppShell.tsx",
    screen("account/AccountScreen"),
    screen("transfer/TransferRun"),
  ],
  shallow: [
    "clients/web/playwright.captures.config.ts",
    "clients/web/index.html",
  ],
  offScreen: {
    [APP]: ["auth/ConfirmEmailScreen", "auth/SignInScreen"].map(screen),
    [SCREENS]: [
      "auth/SecurityScreen", "account/AccountPicker", "analytics/AnalyticsScreen", "order/OrderForm", "order/OrderRun",
      "operations/OperationsScreen", "privacy/PrivacyScreen", "stock/StockScreen", "workshop/WorkshopScreen", "transfer/TransferForm",
    ].map(screen),
  },
};

/** Package names the console resolves to source in this repo, as vite.config.ts and tsconfig.json alias them. */
export const CAPTURE_ALIASES = { "@lab/api-client": "clients/typescript/src/index.ts" };

export const expectedImages = () => CAPTURE_LOCALES.flatMap((loc) => CAPTURE_IDS.flatMap((id) => CAPTURE_THEMES.map((th) => `${CAPTURE_DIR}/${loc}/${id}-${th}.png`)));

const EXTENSIONS = ["", ".ts", ".tsx", ".mts", ".mjs", ".js", ".jsx", ".css", "/index.ts", "/index.tsx"];
const IMPORTS = [/\bfrom\s*["']([^"']+)["']/g, /\bimport\s*["']([^"']+)["']/g, /\bimport\(\s*["']([^"']+)["']\s*\)/g, /@import\s+(?:url\()?["']([^"']+)["']/g];
const TYPE_ONLY = /\b(?:import|export)\s+type\s+(?:\{[^}]*\}|\*(?:\s+as\s+\w+)?|\w+)\s+from\s*["'][^"']+["']/g;

/**
 * The repo file an import names: null when it cannot be found, undefined when it is a third-party package, which the
 * lockfile pins and the fingerprint does not follow. A `.js` specifier also finds the `.ts` source it is compiled from.
 */
function resolveImport(fromFile, spec, root, aliases) {
  if (spec in aliases) return existsSync(join(root, aliases[spec])) ? aliases[spec] : null;
  if (!spec.startsWith("./") && !spec.startsWith("../")) return undefined;
  const base = join(dirname(join(root, fromFile)), spec);
  const stems = /\.jsx?$/.test(spec) ? [base, base.replace(/\.jsx?$/, "")] : [base];
  for (const stem of stems) {
    for (const ext of EXTENSIONS) {
      const candidate = `${stem}${ext}`;
      if (existsSync(candidate) && statSync(candidate).isFile()) return relative(root, candidate);
    }
  }
  return null;
}

/** The modules a file imports, without the type-only imports and re-exports, which TypeScript erases before anything runs. */
export function importsOf(file, root = REPO) {
  const text = readFileSync(join(root, file), "utf8").replace(TYPE_ONLY, "");
  const found = [];
  for (const re of IMPORTS) for (const m of text.matchAll(re)) found.push(m[1]);
  return found;
}

/**
 * The files the captured screens are drawn from, as `CAPTURE_ROOTS` describes them. `staleOffScreen` names every
 * screen listed as off screen that its file no longer imports, so the list cannot outlive the code it describes.
 */
export function captureSources(roots = CAPTURE_ROOTS, root = REPO, aliases = CAPTURE_ALIASES) {
  const seen = new Set();
  const unresolved = [];
  const skipped = new Set();
  const follow = (file, only) => {
    const off = new Set(roots.offScreen?.[file] ?? []);
    for (const spec of importsOf(file, root)) {
      const target = resolveImport(file, spec, root, aliases);
      if (target === undefined) continue;
      if (!target) { unresolved.push(`${file}: ${spec}`); continue; }
      if (off.has(target)) { skipped.add(`${file}: ${target}`); continue; }
      if (only && !only(target)) continue;
      if (/\.(test|spec)\.[cm]?[jt]sx?$/.test(target)) continue;
      visit(target);
    }
  };
  const visit = (file) => {
    if (seen.has(file)) return;
    seen.add(file);
    follow(file);
  };
  for (const file of roots.deep) visit(file);
  for (const file of roots.shallow) {
    if (seen.has(file)) continue;
    seen.add(file);
    follow(file, (target) => target.endsWith(".css"));
  }
  const staleOffScreen = Object.entries(roots.offScreen ?? {}).flatMap(([file, targets]) => targets.filter((t) => !skipped.has(`${file}: ${t}`)).map((t) => `${file}: ${t}`));
  return { files: [...seen].sort(), unresolved, staleOffScreen };
}

function hashFile(root, rel) {
  const buf = readFileSync(join(root, rel));
  const data = rel.endsWith(".png") ? buf : Buffer.from(buf.toString("utf8").replace(/\r\n/g, "\n"));
  return createHash("sha256").update(data).digest("hex");
}

export function currentCaptures(root = REPO, roots = CAPTURE_ROOTS, aliases = CAPTURE_ALIASES) {
  const { files, unresolved, staleOffScreen } = captureSources(roots, root, aliases);
  const sources = Object.fromEntries(files.map((f) => [f, hashFile(root, f)]));
  const dir = join(root, CAPTURE_DIR);
  const pngs = existsSync(dir) ? readdirSync(dir, { recursive: true }).map(String).filter((f) => f.endsWith(".png")).map((f) => `${CAPTURE_DIR}/${f.split("\\").join("/")}`).sort() : [];
  const images = Object.fromEntries(pngs.map((f) => [f, hashFile(root, f)]));
  return { sources, images, unresolved, staleOffScreen };
}

export function compareCaptures(current, lock, expected = expectedImages()) {
  const problems = [];
  for (const u of current.unresolved) problems.push({ kind: "unresolved", path: u });
  for (const u of current.staleOffScreen ?? []) problems.push({ kind: "stale-off-screen", path: u });
  for (const f of expected) if (!(f in current.images)) problems.push({ kind: "missing-image", path: f });
  for (const [f, h] of Object.entries(current.images)) {
    if (!expected.includes(f)) problems.push({ kind: "unexpected-image", path: f });
    else if (!(f in (lock.images ?? {}))) problems.push({ kind: "unrecorded-image", path: f });
    else if (lock.images[f] !== h) problems.push({ kind: "changed-image", path: f });
  }
  for (const [f, h] of Object.entries(current.sources)) {
    if (!(f in (lock.sources ?? {}))) problems.push({ kind: "added-source", path: f });
    else if (lock.sources[f] !== h) problems.push({ kind: "changed-source", path: f });
  }
  for (const f of Object.keys(lock.sources ?? {})) if (!(f in current.sources)) problems.push({ kind: "removed-source", path: f });
  return problems;
}

export function formatCaptureProblems(problems) {
  const label = {
    "changed-source": "the screen changed after the captures were taken",
    "added-source": "the screen now draws on a file the captures never saw",
    "removed-source": "the screen no longer draws on a file the captures saw",
    "missing-image": "capture missing",
    "unexpected-image": "capture nobody shows",
    "unrecorded-image": "capture never recorded",
    "changed-image": "capture differs from the one recorded",
    unresolved: "import that could not be followed",
    "stale-off-screen": "screen left out of the fingerprint that its file no longer imports",
  };
  return [
    `docs-public: the console captures in ${CAPTURE_DIR} are older than the screens they show (${problems.length} finding(s))`,
    ...problems.map((p) => `  ${label[p.kind]}: ${p.path}`),
    "",
    "Run make screenshots. It redraws every capture from the console's demo fixtures and records the new fingerprints",
    `in ${CAPTURE_LOCK}. Commit the images with the lock, then run make docs-public-ack.`,
  ].join("\n");
}

export function readCaptureLock(root = REPO) {
  const file = join(root, CAPTURE_LOCK);
  return existsSync(file) ? JSON.parse(readFileSync(file, "utf8")) : { sources: {}, images: {} };
}

function newestSource(files, root) {
  let newest = { file: null, at: 0 };
  for (const f of files) {
    const at = statSync(join(root, f)).mtimeMs;
    if (at > newest.at) newest = { file: f, at };
  }
  return newest;
}

export function recordCaptures(root = REPO, roots = CAPTURE_ROOTS, expected = expectedImages()) {
  const current = currentCaptures(root, roots);
  if (current.unresolved.length) throw new Error(`cannot record, unresolved imports:\n  ${current.unresolved.join("\n  ")}`);
  if (current.staleOffScreen.length) throw new Error(`cannot record, screens left out of the fingerprint that are no longer imported:\n  ${current.staleOffScreen.join("\n  ")}`);
  const missing = expected.filter((f) => !(f in current.images));
  if (missing.length) throw new Error(`cannot record, captures missing:\n  ${missing.join("\n  ")}`);
  const newest = newestSource(Object.keys(current.sources), root);
  const stale = expected.filter((f) => statSync(join(root, f)).mtimeMs < newest.at);
  if (stale.length) throw new Error(`cannot record, ${newest.file} changed after these captures were written, so run the capture first:\n  ${stale.join("\n  ")}`);
  const unexpected = Object.keys(current.images).filter((f) => !expected.includes(f));
  if (unexpected.length) throw new Error(`cannot record, captures nobody shows (delete them or add them to the gallery):\n  ${unexpected.join("\n  ")}`);
  const lock = { version: 1, sources: current.sources, images: current.images };
  writeFileSync(join(root, CAPTURE_LOCK), `${JSON.stringify(lock, null, 2)}\n`);
  return lock;
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const cmd = process.argv[2];
  try {
    if (cmd === "record") {
      const lock = recordCaptures();
      console.log(`docs-public: recorded ${Object.keys(lock.images).length} captures drawn from ${Object.keys(lock.sources).length} console files in ${CAPTURE_LOCK}`);
    } else if (cmd === "check") {
      const problems = compareCaptures(currentCaptures(), readCaptureLock());
      if (problems.length) { console.error(formatCaptureProblems(problems)); process.exit(1); }
      console.log(`docs-public: every console capture is newer than the screen it shows`);
    } else if (cmd === "list") {
      for (const f of captureSources().files) console.log(f);
    } else {
      console.error("usage: node build/captures.mjs record|check|list");
      process.exit(2);
    }
  } catch (e) {
    console.error(`docs-public: ${e.message}`);
    process.exit(1);
  }
}

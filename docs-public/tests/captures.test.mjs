import { test } from "node:test";
import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, readFileSync, utimesSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { CAPTURE_ALIASES, CAPTURE_DIR, CAPTURE_ROOTS, captureSources, compareCaptures, currentCaptures, expectedImages, formatCaptureProblems, readCaptureLock, recordCaptures } from "../build/captures.mjs";

test("the console captures on the docs home are newer than the screens they show", () => {
  const problems = compareCaptures(currentCaptures(), readCaptureLock());
  assert.deepEqual(problems, [], formatCaptureProblems(problems));
});

test("the fingerprint follows the screens the captures show and nothing else", () => {
  const { files, unresolved } = captureSources();
  assert.deepEqual(unresolved, []);
  for (const f of [...CAPTURE_ROOTS.deep, ...CAPTURE_ROOTS.shallow, "clients/web/e2e/stubbed.ts", "clients/web/src/features/transfer/SagaTimeline.tsx", "clients/web/src/features/transfer/ReceiptPaper.tsx", "clients/web/src/lib/locales/pt.ts", "clients/web/src/styles/tokens.css"]) assert.ok(files.includes(f), `${f} is not fingerprinted`);
  for (const f of ["clients/web/src/features/order/OrderForm.tsx", "clients/web/src/features/analytics/AnalyticsScreen.tsx", "clients/web/src/features/auth/SignInScreen.tsx"]) assert.ok(!files.includes(f), `${f} is not on a captured screen`);
  assert.ok(!files.some((f) => /\.test\.[jt]sx?$/.test(f)), "a unit test is not part of a screen");
});

test("the shell drawn around every captured screen is fingerprinted, its slots and the code behind them included", () => {
  const { files } = captureSources();
  for (const f of ["clients/web/src/features/command/CommandBar.tsx", "clients/web/src/features/analytics/model.ts", "clients/web/src/lib/theme.ts", "clients/web/src/brand.ts", "clients/typescript/src/index.ts", "clients/typescript/src/stream.ts"]) assert.ok(files.includes(f), `${f} is drawn on every capture but is not fingerprinted`);
  assert.ok(!files.some((f) => f.startsWith("clients/typescript/src/generated/")), "the generated contract types are erased before the console runs");
});

test("every screen left out of the fingerprint is one the captures never open", () => {
  const { staleOffScreen } = captureSources();
  assert.deepEqual(staleOffScreen, []);
  const left = Object.values(CAPTURE_ROOTS.offScreen).flat();
  for (const f of ["clients/web/src/features/account/AccountScreen.tsx", "clients/web/src/features/transfer/TransferRun.tsx", "clients/web/src/features/command/CommandBar.tsx", "clients/web/src/layout/AppShell.tsx"]) assert.ok(!left.includes(f), `${f} is drawn on a capture and cannot be left out`);
});

test("the package alias the fingerprint follows is the one the console is built with", () => {
  const vite = readFileSync(join(import.meta.dirname, "../../clients/web/vite.config.ts"), "utf8");
  for (const [name, file] of Object.entries(CAPTURE_ALIASES)) {
    assert.match(file, /^clients\//);
    assert.ok(vite.includes(`"${name}": fileURLToPath(new URL("../${file.slice("clients/".length)}"`), `${name} resolves to another file in vite.config.ts`);
  }
});

test("a screen is followed through aliases and .js specifiers, while type-only imports, packages and listed screens are not", () => {
  const root = mkdtempSync(join(tmpdir(), "captures-shell-"));
  mkdirSync(join(root, "web/src/command"), { recursive: true });
  mkdirSync(join(root, "client/src/generated"), { recursive: true });
  writeFileSync(join(root, "web/src/App.tsx"), [
    'import { useState } from "react";',
    'import { Bar } from "./command/Bar";',
    'import { Other } from "./Other";',
    'import type { Crumb } from "./Crumb";',
    'import type {\n  Wide,\n} from "./Wide";',
    'export type Route = { page: "home" };',
    'const late = 1;',
    "",
  ].join("\n"));
  writeFileSync(join(root, "web/src/command/Bar.tsx"), 'import { errorCode } from "@lab/client";\n');
  writeFileSync(join(root, "web/src/Other.tsx"), "export const Other = 1;\n");
  writeFileSync(join(root, "web/src/Crumb.ts"), "export type Crumb = string;\n");
  writeFileSync(join(root, "web/src/Wide.ts"), "export type Wide = string;\n");
  writeFileSync(join(root, "client/src/index.ts"), 'import type { paths } from "./generated/api.js";\nexport type * as Api from "./generated/api.js";\nexport * from "./stream.js";\n');
  writeFileSync(join(root, "client/src/stream.ts"), "export const errorCode = 1;\n");
  writeFileSync(join(root, "client/src/generated/api.ts"), "export type paths = {};\n");
  const roots = { deep: ["web/src/App.tsx"], shallow: [], offScreen: { "web/src/App.tsx": ["web/src/Other.tsx", "web/src/Gone.tsx"] } };
  const { files, unresolved, staleOffScreen } = captureSources(roots, root, { "@lab/client": "client/src/index.ts" });
  assert.deepEqual(files, ["client/src/index.ts", "client/src/stream.ts", "web/src/App.tsx", "web/src/command/Bar.tsx"]);
  assert.deepEqual(unresolved, []);
  assert.deepEqual(staleOffScreen, ["web/src/App.tsx: web/src/Gone.tsx"]);
  const kinds = compareCaptures({ ...currentCaptures(root, roots, { "@lab/client": "client/src/index.ts" }) }, { sources: {}, images: {} }, []).map((p) => p.kind);
  assert.ok(kinds.includes("stale-off-screen"));
});

test("an entry point contributes its stylesheets, while a screen contributes everything it imports", () => {
  const root = mkdtempSync(join(tmpdir(), "captures-"));
  mkdirSync(join(root, "src/ui"), { recursive: true });
  writeFileSync(join(root, "src/main.tsx"), 'import { App } from "./App";\nimport "./ui/base.css";\n');
  writeFileSync(join(root, "src/App.tsx"), 'import { Other } from "./Other";\n');
  writeFileSync(join(root, "src/Other.tsx"), "export const Other = 1;\n");
  writeFileSync(join(root, "src/ui/base.css"), '@import "./tokens.css";\n');
  writeFileSync(join(root, "src/ui/tokens.css"), ":root{}\n");
  writeFileSync(join(root, "src/Screen.tsx"), 'import { Button } from "./ui/Button";\nconst Lazy = () => import("./Lazy");\n');
  writeFileSync(join(root, "src/ui/Button.tsx"), 'export { cn } from "./cn";\n');
  writeFileSync(join(root, "src/ui/cn.ts"), "export const cn = 1;\n");
  writeFileSync(join(root, "src/Lazy.tsx"), 'import "./Missing";\n');
  const { files, unresolved } = captureSources({ deep: ["src/Screen.tsx"], shallow: ["src/main.tsx"] }, root);
  assert.deepEqual(files, ["src/Lazy.tsx", "src/Screen.tsx", "src/main.tsx", "src/ui/Button.tsx", "src/ui/base.css", "src/ui/cn.ts", "src/ui/tokens.css"]);
  assert.deepEqual(unresolved, ["src/Lazy.tsx: ./Missing"]);
});

test("the check names every way a capture can fall behind its screen", () => {
  const images = Object.fromEntries(expectedImages().map((f) => [f, "png"]));
  const lock = { sources: { "a.tsx": "1", "b.css": "2", "gone.ts": "3" }, images };
  const [first, ...rest] = expectedImages();
  const current = {
    unresolved: [],
    sources: { "a.tsx": "1", "b.css": "changed", "new.ts": "4" },
    images: { ...Object.fromEntries(rest.map((f) => [f, "png"])), [rest[0]]: "redrawn", "docs/imagens/console/en/extra-light.png": "x" },
  };
  const kinds = compareCaptures(current, lock).map((p) => `${p.kind} ${p.path}`).sort();
  assert.deepEqual(kinds, [
    "added-source new.ts",
    "changed-image " + rest[0],
    "changed-source b.css",
    "missing-image " + first,
    "removed-source gone.ts",
    "unexpected-image docs/imagens/console/en/extra-light.png",
  ].sort());
  assert.match(formatCaptureProblems(compareCaptures(current, lock)), /make screenshots/);
});

test("every capture the gallery needs exists in both languages and both themes", () => {
  const recorded = Object.keys(readCaptureLock().images).sort();
  assert.deepEqual(recorded, [...expectedImages()].sort());
  assert.equal(expectedImages().length, 12);
});

test("recording refuses captures older than the screen, and a fresh capture is accepted and then checked", () => {
  const root = mkdtempSync(join(tmpdir(), "captures-record-"));
  mkdirSync(join(root, "src"), { recursive: true });
  mkdirSync(join(root, CAPTURE_DIR, "en"), { recursive: true });
  writeFileSync(join(root, "src/Screen.tsx"), "export const Screen = 1;\n");
  const roots = { deep: ["src/Screen.tsx"], shallow: [] };
  const picture = `${CAPTURE_DIR}/en/screen-light.png`;
  const png = Buffer.from("89504e470d0a1a0a0000000d49484452", "hex");
  writeFileSync(join(root, picture), png);
  const past = new Date(Date.now() - 60_000);
  utimesSync(join(root, picture), past, past);
  assert.throws(() => recordCaptures(root, roots, [picture]), /src\/Screen\.tsx changed after these captures were written/);
  writeFileSync(join(root, picture), png);
  const lock = recordCaptures(root, roots, [picture]);
  assert.deepEqual(Object.keys(lock.sources), ["src/Screen.tsx"]);
  assert.deepEqual(Object.keys(lock.images), [picture]);
  assert.deepEqual(compareCaptures(currentCaptures(root, roots), JSON.parse(readFileSync(join(root, CAPTURE_DIR, "captures.lock.json"), "utf8")), [picture]), []);
  writeFileSync(join(root, "src/Screen.tsx"), "export const Screen = 2;\n");
  assert.deepEqual(compareCaptures(currentCaptures(root, roots), lock, [picture]).map((p) => p.kind), ["changed-source"]);
  writeFileSync(join(root, picture), png);
  writeFileSync(join(root, CAPTURE_DIR, "en/stray-light.png"), png);
  assert.throws(() => recordCaptures(root, roots, [picture]), /captures nobody shows/);
});

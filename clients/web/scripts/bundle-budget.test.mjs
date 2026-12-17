import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { after, describe, it } from "node:test";
import { gzipSync } from "node:zlib";
import { check, markdown, measure, run } from "./bundle-budget.mjs";

const made = [];
after(() => made.forEach((dir) => rmSync(dir, { recursive: true, force: true })));

function build(files, manifest) {
  const dist = mkdtempSync(join(tmpdir(), "bundle-budget-"));
  made.push(dist);
  mkdirSync(join(dist, "assets"));
  mkdirSync(join(dist, ".vite"));
  for (const [name, body] of Object.entries(files)) writeFileSync(join(dist, name), body);
  writeFileSync(join(dist, ".vite", "manifest.json"), JSON.stringify(manifest));
  return dist;
}

const text = (n, seed) => Array.from({ length: n }, (_, i) => String.fromCharCode(33 + ((i * seed) % 90))).join("");

const app = () =>
  build(
    {
      "assets/index.js": text(1000, 7),
      "assets/vendor.js": text(400, 11),
      "assets/Screen.js": text(300, 13),
      "assets/shared.js": text(200, 17),
      "assets/Other.js": text(100, 19),
      "assets/index.css": text(50, 23),
    },
    {
      "index.html": { file: "assets/index.js", src: "index.html", isEntry: true, imports: ["_vendor.js"], dynamicImports: ["src/Screen.tsx", "src/Other.tsx"], css: ["assets/index.css"] },
      "_vendor.js": { file: "assets/vendor.js", name: "vendor" },
      "src/Screen.tsx": { file: "assets/Screen.js", src: "src/Screen.tsx", isDynamicEntry: true, imports: ["index.html", "_shared.js"] },
      "src/Other.tsx": { file: "assets/Other.js", src: "src/Other.tsx", isDynamicEntry: true, imports: ["index.html", "_shared.js"] },
      "_shared.js": { file: "assets/shared.js", name: "shared", imports: ["index.html"] },
    },
  );

const gz = (dist, file) => gzipSync(readFileSync(join(dist, file)), { level: 9 }).length;

describe("measure", () => {
  it("counts the entry and what it imports statically as initial, and leaves dynamic imports and their shared chunks on demand", () => {
    const dist = app();
    const report = measure(dist);
    assert.deepEqual(report.initialJs.files.sort(), ["assets/index.js", "assets/vendor.js"]);
    assert.equal(report.initialJs.bytes, 1400);
    assert.equal(report.initialJs.gzipBytes, gz(dist, "assets/index.js") + gz(dist, "assets/vendor.js"));
    assert.equal(report.allJs.bytes, 2000);
    assert.deepEqual(
      report.chunks.filter((c) => !c.initial).map((c) => c.file).sort(),
      ["assets/Other.js", "assets/Screen.js", "assets/shared.js"],
    );
    assert.deepEqual(report.onDemand, [
      { source: "src/Other.tsx", file: "assets/Other.js" },
      { source: "src/Screen.tsx", file: "assets/Screen.js" },
    ]);
    assert.equal(report.initialCss.bytes, 50);
  });

  it("counts what each screen adds to the initial JS: its own chunk and the shared chunks it imports statically, never what is already initial", () => {
    const dist = app();
    const report = measure(dist);
    const [other, screen] = report.screens;
    assert.equal(screen.source, "src/Screen.tsx");
    assert.deepEqual(screen.files, ["assets/Screen.js", "assets/shared.js"]);
    assert.equal(screen.bytes, 500);
    assert.equal(screen.gzipBytes, gz(dist, "assets/Screen.js") + gz(dist, "assets/shared.js"));
    assert.deepEqual(screen.firstLoad, { bytes: 1900, gzipBytes: report.initialJs.gzipBytes + screen.gzipBytes });
    assert.equal(other.source, "src/Other.tsx");
    assert.deepEqual(other.files, ["assets/Other.js", "assets/shared.js"]);
    assert.equal(other.bytes, 300);
  });

  it("refuses a build without a manifest entry for index.html", () => {
    const dist = build({ "assets/a.js": "x" }, { "src/a.ts": { file: "assets/a.js", isEntry: true } });
    assert.throws(() => measure(dist), /no index\.html entry/);
  });
});

describe("check", () => {
  const report = () => measure(app());
  const roomy = { maxBytes: 10_000, maxGzipBytes: 10_000 };
  const budget = (initialJs, onDemand = ["src/Screen.tsx", "src/Other.tsx"]) => ({ initialJs, screens: Object.fromEntries(onDemand.map((source) => [source, roomy])) });

  it("passes a build within the budget, including exactly at the limit", () => {
    const r = report();
    assert.deepEqual(check(r, budget({ maxBytes: 1400, maxGzipBytes: r.initialJs.gzipBytes })), []);
  });

  it("fails when the initial JS grows past the byte budget by one byte", () => {
    const r = report();
    assert.deepEqual(check(r, budget({ maxBytes: 1399, maxGzipBytes: 10_000 })), ["initial JS is 1400 bytes, over the budget of 1399"]);
  });

  it("fails when the gzipped initial JS grows past its budget", () => {
    const r = report();
    const max = r.initialJs.gzipBytes - 1;
    assert.deepEqual(check(r, budget({ maxBytes: 10_000, maxGzipBytes: max })), [`initial JS is ${r.initialJs.gzipBytes} bytes gzipped, over the budget of ${max}`]);
  });

  it("fails when a screen that should load on demand has no chunk of its own, because something imports it statically", () => {
    const r = report();
    assert.deepEqual(check(r, budget({ maxBytes: 10_000, maxGzipBytes: 10_000 }, ["src/Screen.tsx", "src/Other.tsx", "src/Eager.tsx"])), [
      "src/Eager.tsx should load on demand, but the build has no chunk of its own for it",
    ]);
  });

  it("passes a screen that adds exactly its budget, and fails it one byte past, in bytes and gzipped", () => {
    const r = report();
    const screen = r.screens.find((s) => s.source === "src/Screen.tsx");
    const at = { initialJs: roomy, screens: { "src/Screen.tsx": { maxBytes: 500, maxGzipBytes: screen.gzipBytes }, "src/Other.tsx": roomy } };
    assert.deepEqual(check(r, at), []);
    assert.deepEqual(check(r, { initialJs: roomy, screens: { "src/Screen.tsx": { maxBytes: 499, maxGzipBytes: screen.gzipBytes - 1 }, "src/Other.tsx": roomy } }), [
      "src/Screen.tsx adds 500 bytes to the initial JS, over its budget of 499",
      `src/Screen.tsx adds ${screen.gzipBytes} bytes gzipped to the initial JS, over its budget of ${screen.gzipBytes - 1}`,
    ]);
  });

  it("holds every listed screen to its own budget, counting the shared chunks each one downloads", () => {
    const r = report();
    assert.deepEqual(check(r, { initialJs: roomy, screens: { "src/Screen.tsx": { maxBytes: 450, maxGzipBytes: 10_000 }, "src/Other.tsx": { maxBytes: 250, maxGzipBytes: 10_000 } } }), [
      "src/Screen.tsx adds 500 bytes to the initial JS, over its budget of 450",
      "src/Other.tsx adds 300 bytes to the initial JS, over its budget of 250",
    ]);
  });

  it("fails when the build loads a screen on demand that the budget does not list, so a new screen cannot ship uncapped", () => {
    const r = report();
    assert.deepEqual(check(r, budget({ maxBytes: 10_000, maxGzipBytes: 10_000 }, ["src/Screen.tsx"])), [
      "src/Other.tsx loads on demand but has no budget of its own in bundle-budget.json",
    ]);
    assert.deepEqual(check(r, { initialJs: roomy }), [
      "src/Other.tsx loads on demand but has no budget of its own in bundle-budget.json",
      "src/Screen.tsx loads on demand but has no budget of its own in bundle-budget.json",
    ]);
  });

  it("fails when the chunk of an on-demand screen is pulled into the initial JS", () => {
    const dist = build(
      { "assets/index.js": "a", "assets/Screen.js": "b" },
      {
        "index.html": { file: "assets/index.js", src: "index.html", isEntry: true, imports: ["src/Screen.tsx"] },
        "src/Screen.tsx": { file: "assets/Screen.js", src: "src/Screen.tsx", isDynamicEntry: true },
      },
    );
    assert.deepEqual(check(measure(dist), budget({ maxBytes: 10_000, maxGzipBytes: 10_000 }, ["src/Screen.tsx"])), [
      "src/Screen.tsx should load on demand, but its chunk assets/Screen.js is part of the initial JS",
    ]);
  });
});

describe("run", () => {
  it("writes the JSON and markdown report, with the problems, for the CI artifact", () => {
    const dist = app();
    const root = mkdtempSync(join(tmpdir(), "bundle-budget-out-"));
    made.push(root);
    const budgetFile = join(root, "budget.json");
    writeFileSync(budgetFile, JSON.stringify({ initialJs: { maxBytes: 1000, maxGzipBytes: 10_000 }, screens: { "src/Screen.tsx": { maxBytes: 1000, maxGzipBytes: 10_000 } } }));
    const out = join(root, "report");

    const { problems, text: md } = run({ dist, budgetFile, out });

    assert.deepEqual(problems, ["initial JS is 1400 bytes, over the budget of 1000", "src/Other.tsx loads on demand but has no budget of its own in bundle-budget.json"]);
    const json = JSON.parse(readFileSync(join(out, "report.json"), "utf8"));
    assert.equal(json.initialJs.bytes, 1400);
    assert.deepEqual(json.problems, problems);
    assert.equal(readFileSync(join(out, "report.md"), "utf8"), md);
    assert.match(md, /The build breaks the budget/);
    assert.match(md, /\| Initial JS \(2 files\) \| 1400 /);
    assert.match(md, /\| `assets\/Screen\.js` \| on demand \| `src\/Screen\.tsx` \| 300 \|/);
    assert.match(md, /\| `assets\/shared\.js` \| on demand \| shared \| 200 \|/);
    assert.match(md, /\| `src\/Screen\.tsx` \| 500 in 2 files \| \d+ \| 1000 \(50\.0% used\) \| 1900 \(1\.9 KB\) \| \d+ \|/);
    assert.match(md, /\| `src\/Other\.tsx` \| 300 in 2 files \| \d+ \| none \| 1700 /);
    assert.deepEqual(json.screens.map((s) => [s.source, s.bytes]), [["src/Other.tsx", 300], ["src/Screen.tsx", 500]]);
  });

  it("names the build it measured in the report's heading", () => {
    const r = measure(app());
    assert.match(markdown(r, { initialJs: { maxBytes: 2000, maxGzipBytes: 10_000 } }, [], "Console bundle as the VPS builds it"), /^## Console bundle as the VPS builds it\n/);
    assert.match(markdown(r, { initialJs: { maxBytes: 2000, maxGzipBytes: 10_000 } }, []), /^## Console bundle\n/);
  });

  it("says the build fits when it does", () => {
    const r = measure(app());
    assert.match(markdown(r, { initialJs: { maxBytes: 2000, maxGzipBytes: 10_000 } }, []), /The initial JS fits the budget/);
  });
});

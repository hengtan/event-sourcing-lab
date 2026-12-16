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

  it("refuses a build without a manifest entry for index.html", () => {
    const dist = build({ "assets/a.js": "x" }, { "src/a.ts": { file: "assets/a.js", isEntry: true } });
    assert.throws(() => measure(dist), /no index\.html entry/);
  });
});

describe("check", () => {
  const report = () => measure(app());
  const budget = (initialJs, onDemand = ["src/Screen.tsx", "src/Other.tsx"]) => ({ initialJs, onDemand });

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
    assert.deepEqual(check(r, budget({ maxBytes: 10_000, maxGzipBytes: 10_000 }, ["src/Screen.tsx", "src/Eager.tsx"])), [
      "src/Eager.tsx should load on demand, but the build has no chunk of its own for it",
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
    writeFileSync(budgetFile, JSON.stringify({ initialJs: { maxBytes: 1000, maxGzipBytes: 10_000 }, onDemand: ["src/Screen.tsx"] }));
    const out = join(root, "report");

    const { problems, text: md } = run({ dist, budgetFile, out });

    assert.deepEqual(problems, ["initial JS is 1400 bytes, over the budget of 1000"]);
    const json = JSON.parse(readFileSync(join(out, "report.json"), "utf8"));
    assert.equal(json.initialJs.bytes, 1400);
    assert.deepEqual(json.problems, problems);
    assert.equal(readFileSync(join(out, "report.md"), "utf8"), md);
    assert.match(md, /The build breaks the budget/);
    assert.match(md, /\| Initial JS \(2 files\) \| 1400 /);
    assert.match(md, /\| `assets\/Screen\.js` \| on demand \| `src\/Screen\.tsx` \| 300 \|/);
    assert.match(md, /\| `assets\/shared\.js` \| on demand \| shared \| 200 \|/);
  });

  it("says the build fits when it does", () => {
    const r = measure(app());
    assert.match(markdown(r, { initialJs: { maxBytes: 2000, maxGzipBytes: 10_000 } }, []), /The initial JS fits the budget/);
  });
});

import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { after, describe, it } from "node:test";

const script = resolve(dirname(fileURLToPath(import.meta.url)), "../../../scripts/vps/prune-console-assets.sh");
const made = [];
after(() => made.forEach((dir) => rmSync(dir, { recursive: true, force: true })));

function server() {
  const dir = mkdtempSync(join(tmpdir(), "prune-assets-"));
  made.push(dir);
  const assets = join(dir, "web", "assets");
  mkdirSync(assets, { recursive: true });
  return { assets, list: join(dir, "console-assets") };
}

function deploy({ assets, list }, release) {
  for (const name of release) writeFileSync(join(assets, name), name);
  writeFileSync(`${list}.new`, release.join("\n") + "\n");
  return spawnSync("bash", [script, assets, list], { encoding: "utf8" });
}

const files = (assets) => readdirSync(assets).sort();

const v1 = ["index-A.js", "StockScreen-A.js", "index-A.css"];
const v2 = ["index-B.js", "StockScreen-B.js", "index-A.css"];
const v3 = ["index-C.js", "StockScreen-B.js", "index-C.css"];

describe("prune-console-assets.sh", () => {
  it("removes nothing on the first deploy that has a list, since it cannot tell which old files a tab still needs", () => {
    const vps = server();
    writeFileSync(join(vps.assets, "legacy-Z.js"), "z");
    const run = deploy(vps, v1);
    assert.equal(run.status, 0, run.stderr);
    assert.deepEqual(files(vps.assets), [...v1, "legacy-Z.js"].sort());
    assert.equal(readFileSync(vps.list, "utf8"), v1.join("\n") + "\n");
    assert.ok(!existsSync(`${vps.list}.new`));
  });

  it("keeps the release just shipped and the one before it, and removes anything older", () => {
    const vps = server();
    writeFileSync(join(vps.assets, "legacy-Z.js"), "z");
    deploy(vps, v1);

    const second = deploy(vps, v2);
    assert.equal(second.status, 0, second.stderr);
    assert.deepEqual(files(vps.assets), [...new Set([...v1, ...v2])].sort());

    const third = deploy(vps, v3);
    assert.equal(third.status, 0, third.stderr);
    assert.deepEqual(files(vps.assets), [...new Set([...v2, ...v3])].sort());
    assert.ok(existsSync(join(vps.assets, "index-A.css")), "a file v2 shares with v1 is still v2's");
    assert.ok(!existsSync(join(vps.assets, "StockScreen-A.js")));
    assert.equal(readFileSync(vps.list, "utf8"), v3.join("\n") + "\n");
  });

  it("serves a rolled back release whole again, under the same chunk names it had before", () => {
    const vps = server();
    deploy(vps, v1);
    deploy(vps, v2);
    deploy(vps, v3);
    assert.ok(!existsSync(join(vps.assets, "StockScreen-A.js")));
    const rollback = deploy(vps, v1);
    assert.equal(rollback.status, 0, rollback.stderr);
    assert.deepEqual(files(vps.assets), [...new Set([...v3, ...v1])].sort());
  });

  it("keeps the previous release when the same asset list ships twice, as a backend-only commit or a rerun of the deploy does", () => {
    const vps = server();
    deploy(vps, v1);
    deploy(vps, v2);

    const rerun = deploy(vps, v2);
    assert.equal(rerun.status, 0, rerun.stderr);
    assert.deepEqual(files(vps.assets), [...new Set([...v1, ...v2])].sort());
    assert.ok(existsSync(join(vps.assets, "StockScreen-A.js")), "a tab still on v1 can open its stock screen");
    assert.equal(readFileSync(vps.list, "utf8"), v2.join("\n") + "\n");
    assert.ok(!existsSync(`${vps.list}.new`));

    const reordered = deploy(vps, [...v2].reverse());
    assert.equal(reordered.status, 0, reordered.stderr);
    assert.deepEqual(files(vps.assets), [...new Set([...v1, ...v2])].sort());

    const next = deploy(vps, v3);
    assert.equal(next.status, 0, next.stderr);
    assert.deepEqual(files(vps.assets), [...new Set([...v2, ...v3])].sort());
    assert.equal(readFileSync(vps.list, "utf8"), v3.join("\n") + "\n");
  });

  it("refuses to prune without the new release's list, and removes nothing", () => {
    const vps = server();
    deploy(vps, v1);
    writeFileSync(join(vps.assets, "old-Y.js"), "y");
    const run = spawnSync("bash", [script, vps.assets, vps.list], { encoding: "utf8" });
    assert.equal(run.status, 1);
    assert.match(run.stderr, /no list of the new release/);
    assert.ok(existsSync(join(vps.assets, "old-Y.js")));
  });
});

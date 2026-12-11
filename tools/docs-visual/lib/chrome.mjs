import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { spawn, execFileSync } from "node:child_process";
import { toolDir } from "./draw.mjs";

export function findChrome() {
  const candidates = [process.env.CHROME_PATH, "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"].filter(Boolean);
  for (const c of candidates) if (fs.existsSync(c)) return c;
  for (const name of ["google-chrome", "google-chrome-stable", "chromium", "chromium-browser"]) {
    try {
      const p = execFileSync("which", [name], { encoding: "utf8" }).trim();
      if (p) return p;
    } catch {
      continue;
    }
  }
  throw new Error("Chrome not found. Install Google Chrome or Chromium, or set CHROME_PATH.");
}

const lintScript = `
(async () => {
  await document.fonts.ready;
  const issues = [];
  const texts = [...document.querySelectorAll("svg text")];
  const fontOk = document.fonts.check("15px 'Geist Variable'");
  if (!fontOk) issues.push("font Geist Variable not loaded");
  const boxes = [...document.querySelectorAll("svg rect.box, svg rect.box-planned, svg rect.note")].map((r) => r.getBBox());
  const tb = texts.map((t) => ({ t, b: t.getBBox(), label: t.textContent }));
  for (const { t, b, label } of tb) {
    const max = t.getAttribute("data-max");
    if (max && b.width > Number(max) + 0.5) issues.push("overflow " + Math.round(b.width) + ">" + max + ": " + label);
    if (t.classList.contains("elabel")) {
      for (const r of boxes) {
        const ox = Math.min(b.x + b.width, r.x + r.width) - Math.max(b.x, r.x);
        const oy = Math.min(b.y + b.height, r.y + r.height) - Math.max(b.y, r.y);
        if (ox > 2 && oy > 2) issues.push("label over box: " + label);
      }
    }
  }
  for (let i = 0; i < tb.length; i++) for (let j = i + 1; j < tb.length; j++) {
    const a = tb[i].b, c = tb[j].b;
    const ox = Math.min(a.x + a.width, c.x + c.width) - Math.max(a.x, c.x);
    const oy = Math.min(a.y + a.height, c.y + c.height) - Math.max(a.y, c.y);
    if (ox > 2 && oy > 3) issues.push("text overlap: " + tb[i].label + " | " + tb[j].label);
  }
  const svg = document.querySelector("svg").getBBox();
  const root = document.querySelector("svg");
  for (const { b, label } of tb) {
    if (b.x < -0.5 || b.x + b.width > Number(root.getAttribute("width")) + 0.5) issues.push("text outside canvas: " + label);
  }
  document.getElementById("lint").textContent = JSON.stringify(issues);
})();
`;

function html(svg) {
  const f = (n) => "file://" + path.join(toolDir, "fonts", n);
  return `<!doctype html><html><head><meta charset="utf-8"><style>
@font-face{font-family:'Geist Variable';src:url('${f("geist-latin-wght-normal.woff2")}') format('woff2');font-weight:100 900}
@font-face{font-family:'Geist Mono Variable';src:url('${f("geist-mono-latin-wght-normal.woff2")}') format('woff2');font-weight:100 900}
html,body{margin:0;background:#fff}svg{display:block}
</style></head><body>${svg}<pre id="lint" style="display:none"></pre><script>${lintScript}</script></body></html>`;
}

function dims(svg) {
  const m = /<svg[^>]*width="(\d+)" height="(\d+)"/.exec(svg);
  return { w: Number(m[1]), h: Number(m[2]) };
}

function run(args, { wait, timeoutMs = 60000 }) {
  return new Promise((resolve, reject) => {
    const profile = fs.mkdtempSync(path.join(os.tmpdir(), "docs-visual-"));
    const child = spawn(findChrome(), ["--headless=new", "--disable-gpu", "--no-first-run", "--no-default-browser-check", "--hide-scrollbars", "--allow-file-access-from-files", `--user-data-dir=${profile}`, ...args], { detached: true, stdio: ["ignore", "pipe", "ignore"] });
    let out = "";
    child.stdout.on("data", (c) => (out += c));
    const done = (err) => {
      clearInterval(poll);
      clearTimeout(timer);
      try {
        process.kill(-child.pid, "SIGKILL");
      } catch {
        void 0;
      }
      fs.rmSync(profile, { recursive: true, force: true });
      err ? reject(err) : resolve(out);
    };
    const timer = setTimeout(() => done(wait ? new Error("chrome timed out") : null), timeoutMs);
    let last = -1;
    const poll = setInterval(() => {
      if (!wait) return;
      if (fs.existsSync(wait)) {
        const size = fs.statSync(wait).size;
        if (size > 0 && size === last) done();
        last = size;
      }
    }, 400);
    child.on("exit", () => !wait && done());
  });
}

export async function lint(svg, tmpDir) {
  const page = path.join(tmpDir, "lint.html");
  fs.writeFileSync(page, html(svg));
  const dom = await run(["--dump-dom", "--virtual-time-budget=6000", "file://" + page], {});
  const m = /<pre id="lint"[^>]*>(.*?)<\/pre>/s.exec(dom);
  if (!m) return ["lint did not run"];
  return JSON.parse(m[1].replace(/&quot;/g, '"').replace(/&amp;/g, "&").replace(/&lt;/g, "<").replace(/&gt;/g, ">"));
}

export async function screenshot(svg, pngPath, tmpDir, scale = 2) {
  const { w, h } = dims(svg);
  const page = path.join(tmpDir, "shot.html");
  fs.writeFileSync(page, html(svg));
  fs.rmSync(pngPath, { force: true });
  await run([`--screenshot=${pngPath}`, `--window-size=${w},${h}`, `--force-device-scale-factor=${scale}`, "--virtual-time-budget=6000", "file://" + page], { wait: pngPath });
  return { w: w * scale, h: h * scale };
}

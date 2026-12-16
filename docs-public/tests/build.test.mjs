import { test, before } from "node:test";
import assert from "node:assert/strict";
import { readFileSync, existsSync, statSync } from "node:fs";
import { join, dirname, relative } from "node:path";
import { PUBLIC, buildInto, fingerprint, walk } from "./helpers.mjs";

const BASE = "/docs/";
let out;
before(() => { out = buildInto(); });

test("the build is deterministic", () => {
  assert.equal(fingerprint(buildInto()), fingerprint(out));
});

test("a Pages build under another base path has the same pages", () => {
  const pages = buildInto({ DOCS_PUBLIC_BASE: "/event-sourcing-lab/", DOCS_PUBLIC_TRYIT: "off" });
  const rel = (d) => walk(d).filter((f) => f.endsWith("index.html")).map((f) => relative(d, f)).sort();
  assert.deepEqual(rel(pages), rel(out));
  const html = readFileSync(join(pages, "en/reference/index.html"), "utf8");
  assert.match(html, /data-tryit="off"/);
  assert.doesNotMatch(html, /<form id="signin"/);
});

const attrs = (html) => [...html.matchAll(/\s(?:href|src|poster)="([^"]*)"/g)].map((m) => m[1]);
const ids = (html) => new Set([...html.matchAll(/\sid="([^"]+)"/g)].map((m) => m[1]));
const resolveFile = (url) => {
  const p = decodeURIComponent(url.slice(BASE.length));
  const f = join(out, p);
  if (existsSync(f) && statSync(f).isDirectory()) return join(f, "index.html");
  return f;
};

test("every internal link, image, script and anchor resolves", () => {
  const bad = [];
  const cache = new Map();
  const idsOf = (f) => cache.get(f) ?? cache.set(f, ids(readFileSync(f, "utf8"))).get(f);
  for (const page of walk(out).filter((f) => f.endsWith(".html"))) {
    const html = readFileSync(page, "utf8");
    for (const raw of attrs(html)) {
      if (/^(mailto:|data:|javascript:)/.test(raw) || raw === "" ) continue;
      if (/^https?:\/\//.test(raw)) continue;
      const [pathPart, hash] = raw.split("#");
      const [filePart] = pathPart.split("?");
      let target = page;
      if (filePart) {
        if (!filePart.startsWith(BASE)) { bad.push(`${relative(out, page)}: not under the base path: ${raw}`); continue; }
        target = resolveFile(filePart);
        if (!existsSync(target)) { bad.push(`${relative(out, page)}: missing ${raw}`); continue; }
      }
      const dyn = /\?s=([a-z]+)$/.exec(pathPart);
      if (hash && dyn && hash.startsWith("tag/")) {
        const loc = pathPart.split("/")[2];
        const spec = JSON.parse(readFileSync(join(out, `assets/openapi/${loc}/${dyn[1]}.json`), "utf8"));
        const [, , method, ...rest] = hash.split("/");
        const op = spec.paths?.["/" + rest.join("/")]?.[method.toLowerCase()];
        if (!op) bad.push(`${relative(out, page)}: no operation for ${raw}`);
        continue;
      }
      if (hash && target.endsWith(".html") && !idsOf(target).has(hash)) bad.push(`${relative(out, page)}: no #${hash} in ${relative(out, target)}`);
    }
  }
  assert.deepEqual(bad, []);
});

test("external links go only to the repository, the demo and the owner site", () => {
  const allowed = [/^https:\/\/github\.com\/hengtan\/event-sourcing-lab(\/|$)/, /^https:\/\/lab\.mocktstudio\.com(\/|$)/, /^https:\/\/mocktstudio\.com\/?$/];
  const bad = new Set();
  for (const page of walk(out).filter((f) => f.endsWith(".html"))) {
    for (const url of attrs(readFileSync(page, "utf8")).filter((u) => /^https?:\/\//.test(u))) if (!allowed.some((re) => re.test(url))) bad.add(`${relative(out, page)}: ${url}`);
  }
  assert.deepEqual([...bad], []);
});

test("pages load nothing from another origin: no CDN, no remote fonts, no analytics", () => {
  const bad = [];
  for (const page of walk(out).filter((f) => f.endsWith(".html"))) {
    const html = readFileSync(page, "utf8");
    for (const m of html.matchAll(/<(script|link|img|source|iframe)\b[^>]*?\s(?:src|href)="(https?:)?\/\/[^"]*"/g)) {
      if (m[1] === "link" && /rel="alternate"|rel="canonical"/.test(m[0])) continue;
      bad.push(`${relative(out, page)}: ${m[0].slice(0, 90)}`);
    }
  }
  for (const css of walk(out).filter((f) => f.endsWith(".css"))) {
    const text = readFileSync(css, "utf8");
    if (/@import|url\(\s*["']?(https?:)?\/\//.test(text)) bad.push(`${relative(out, css)}: remote url or import`);
  }
  for (const js of walk(join(out, "assets")).filter((f) => /\/(app|theme|reference)\.js$/.test(f))) {
    if (/https?:\/\/(?!lab\.mocktstudio\.com)/.test(readFileSync(js, "utf8"))) bad.push(`${relative(out, js)}: hard-coded remote URL`);
  }
  assert.deepEqual(bad, []);
});

test("fonts are self-hosted Geist", () => {
  assert.ok(existsSync(join(out, "assets/fonts/geist.woff2")));
  assert.ok(existsSync(join(out, "assets/fonts/geist-mono.woff2")));
  assert.match(readFileSync(join(out, "assets/site.css"), "utf8"), /url\("fonts\/geist\.woff2"\)/);
});

test("a page weighs under 150 KB of HTML, CSS and JS, images and the lazy Scalar bundle aside", () => {
  const css = statSync(join(out, "assets/site.css")).size;
  const js = ["app.js", "theme.js"].reduce((n, f) => n + statSync(join(out, "assets", f)).size, 0);
  const heavy = [];
  for (const page of walk(out).filter((f) => f.endsWith(".html"))) {
    const html = statSync(page).size;
    const extra = /\/reference\//.test(page) ? statSync(join(out, "assets/reference.js")).size : 0;
    const total = html + css + js + extra;
    if (total > 150 * 1024) heavy.push(`${relative(out, page)}: ${(total / 1024).toFixed(1)} KB`);
  }
  assert.deepEqual(heavy, []);
});

test("the root page redirects by stored or browser language and the 404 page exists", () => {
  const root = readFileSync(join(out, "assets/root.js"), "utf8");
  assert.match(root, /ls_docs_lang/);
  assert.match(root, /navigator\.language/);
  assert.match(readFileSync(join(out, "index.html"), "utf8"), /assets\/root\.js/);
  assert.ok(existsSync(join(out, "404.html")));
});

test("the default build has no demo hint and no credentials", () => {
  const html = readFileSync(join(out, "en/reference/index.html"), "utf8");
  assert.doesNotMatch(html, /class="demo-hint"/);
  const hinted = buildInto({ DOCS_PUBLIC_DEMO_HINT: "visitor@example.com / ask the owner" });
  assert.match(readFileSync(join(hinted, "en/reference/index.html"), "utf8"), /class="demo-hint"/);
});

test("the search index covers guides, failures, decisions and operations in both languages", () => {
  for (const loc of ["en", "pt"]) {
    const idx = JSON.parse(readFileSync(join(out, `assets/search-${loc}.json`), "utf8"));
    const groups = new Set(idx.map((e) => e.g));
    assert.deepEqual([...groups].sort(), ["decisions", "failures", "guides", "operations"]);
    assert.ok(idx.length > 100);
  }
});

test("every row of the failure matrix is its own search entry that lands on its module", () => {
  for (const [loc, word] of [["en", "signature"], ["pt", "assinatura"]]) {
    const idx = JSON.parse(readFileSync(join(out, `assets/search-${loc}.json`), "utf8"));
    const rows = idx.filter((e) => e.g === "failures");
    const table = readFileSync(join(PUBLIC, "content", loc, "failures.md"), "utf8").split("\n").filter((l) => /^\| (?!-)/.test(l) && !/^\| (Failure|Falha) \|/.test(l));
    assert.equal(rows.length, table.length, `${loc}: one search entry per failure row`);
    const hit = rows.find((e) => e.t.toLowerCase().includes(word));
    assert.ok(hit, `${loc}: no failure row mentions ${word}`);
    assert.equal(hit.u, `${loc}/failures/#ledger`);
  }
});

test("a markdown table renders as a labelled, scrollable table with inline code", () => {
  const html = readFileSync(join(out, "en/failures/index.html"), "utf8");
  const tables = html.match(/<div class="table" role="region" aria-label="Failure, Response, Test" tabindex="0"><table>/g) ?? [];
  assert.equal(tables.length, 7);
  assert.match(html, /<th scope="col">Failure<\/th>/);
  assert.match(html, /<td><code>tests\/Unit\/Lab\.Ledger\.Tests\/JournalTests\.cs<\/code> <code>An_unbalanced_journal_is_refused<\/code><\/td>/);
  assert.doesNotMatch(html, /<p>\| /, "a table row leaked into a paragraph");
});

test("no page needs an inline script or event handler, so the CSP stays script-src 'self'", () => {
  const csp = readFileSync(join(PUBLIC, "deploy/csp.txt"), "utf8");
  assert.match(csp, /script-src 'self';/);
  const offenders = [];
  for (const page of walk(out).filter((f) => f.endsWith(".html"))) {
    const html = readFileSync(page, "utf8");
    if (/<script(?![^>]*(?:\ssrc=|type="application\/json"))[^>]*>/i.test(html)) offenders.push(`${relative(out, page)}: inline script`);
    if (/\son[a-z]+\s*=\s*["']/i.test(html)) offenders.push(`${relative(out, page)}: inline handler`);
    if (/href\s*=\s*["']\s*javascript:/i.test(html)) offenders.push(`${relative(out, page)}: javascript: link`);
  }
  assert.deepEqual(offenders, []);
});

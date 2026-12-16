import { test, before } from "node:test";
import assert from "node:assert/strict";
import { existsSync, readFileSync, statSync } from "node:fs";
import { dirname, join, relative } from "node:path";
import { PUBLIC, buildInto, walk } from "./helpers.mjs";
import { SERVICES } from "../build/lib/api.mjs";
import { decisionLog } from "../build/lib/model.mjs";
import { toMarkdown } from "../build/lib/mdcopy.mjs";

const BASE = "/docs/";
let out;
before(() => { out = buildInto(); });

const pagesOf = () => walk(out).filter((f) => f.endsWith("/index.html") && /\/(en|pt)\//.test(f));
const internal = (text) => [...text.matchAll(/\]\((\/[^)\s]+)\)/g)].map((m) => m[1]);
const fileFor = (url) => {
  const path = decodeURIComponent(url.split("#")[0].split("?")[0].slice(BASE.length));
  const f = join(out, path);
  return existsSync(f) && statSync(f).isDirectory() ? join(f, "index.html") : f;
};

test("every page has a Markdown copy next to it, announced in its head and behind its copy button", () => {
  const bad = [];
  for (const page of pagesOf()) {
    const md = join(dirname(page), "index.md");
    const url = `${BASE}${relative(out, md)}`;
    const html = readFileSync(page, "utf8");
    if (!existsSync(md)) bad.push(`${relative(out, page)}: no index.md`);
    if (!html.includes(`<link rel="alternate" type="text/markdown" href="${url}">`)) bad.push(`${relative(out, page)}: no alternate link to ${url}`);
    if (/<nav class="crumbs"/.test(html) && !html.includes(`data-copy-page="${url}"`)) bad.push(`${relative(out, page)}: no copy button for ${url}`);
  }
  assert.ok(pagesOf().length > 100);
  assert.deepEqual(bad, []);
});

test("the Markdown copies start with the title and lead and keep no build syntax", () => {
  const bad = [];
  for (const f of walk(out).filter((x) => x.endsWith(".md"))) {
    const md = readFileSync(f, "utf8");
    if (!/^# \S.*\n\n\S/.test(md)) bad.push(`${relative(out, f)}: does not open with a title and a lead`);
    const leak = /^@(figure|example|operations|ruled-out|supersedes|superseded-by)\b|^:::|\{#[\w-]+\}|\]\((?:step|area|decision|repo|page):|<(?:nav|div|section|a|span)\b/m.exec(md);
    if (leak) bad.push(`${relative(out, f)}: build syntax left in the copy ("${leak[0]}")`);
  }
  assert.deepEqual(bad, []);
});

test("llms.txt lists every page in both languages and one OpenAPI file per service and language", () => {
  const llms = readFileSync(join(out, "llms.txt"), "utf8");
  const listed = new Set(internal(llms));
  const pages = pagesOf().map((p) => `${BASE}${relative(out, join(dirname(p), "index.md"))}`);
  assert.deepEqual(pages.filter((u) => !listed.has(u)), [], "a page is missing from llms.txt");
  for (const loc of ["en", "pt"]) {
    assert.match(llms, new RegExp(`^## ${loc === "en" ? "English" : "Português"}$`, "m"));
    for (const s of SERVICES) assert.ok(listed.has(`${BASE}assets/openapi/${loc}/${s}.json`), `${loc}/${s}: no OpenAPI entry`);
  }
  assert.equal(listed.size, pages.length + SERVICES.length * 2, "llms.txt lists something that is neither a page nor an OpenAPI file");
});

test("every link in the Markdown copies and in llms.txt points at a file the build wrote", () => {
  const bad = [];
  for (const f of [...walk(out).filter((x) => x.endsWith(".md")), join(out, "llms.txt")]) {
    for (const url of internal(readFileSync(f, "utf8"))) {
      if (!url.startsWith(BASE)) { bad.push(`${relative(out, f)}: not under the base path: ${url}`); continue; }
      const target = fileFor(url);
      if (!existsSync(target)) { bad.push(`${relative(out, f)}: missing ${url}`); continue; }
      const hash = url.split("#")[1];
      if (hash && !url.includes("?") && target.endsWith(".html") && !readFileSync(target, "utf8").includes(` id="${hash}"`)) bad.push(`${relative(out, f)}: no #${hash} in ${relative(out, target)}`);
    }
  }
  assert.deepEqual(bad, []);
});

test("the decision log renders what was ruled out and the chain from a superseded decision to its successor", () => {
  for (const [loc, ruled, chip, byShort, by, replaces] of [["en", "Ruled out", "Superseded", "by", "Superseded by", "Replaces"], ["pt", "Descartado", "Substituída", "por", "Substituída por", "Substitui"]]) {
    const src = readFileSync(join(PUBLIC, "content", loc, "decisions.md"), "utf8");
    const html = readFileSync(join(out, loc, "decisions/index.html"), "utf8");
    const md = readFileSync(join(out, loc, "decisions/index.md"), "utf8");
    const ruledCount = (src.match(/^@ruled-out /gm) ?? []).length;
    assert.ok(ruledCount > 10, `${loc}: too few ruled-out lines`);
    assert.equal((html.match(new RegExp(`<span class="adr-k">${ruled}</span>`, "g")) ?? []).length, ruledCount, `${loc}: every ruled-out line renders`);
    assert.equal((md.match(new RegExp(`^${ruled}: `, "gm")) ?? []).length, ruledCount, `${loc}: every ruled-out line reaches the Markdown copy`);
    const chains = [...src.matchAll(/\{#([\w-]+)\}\n\n@superseded-by ([\w-]+)$/gm)];
    assert.ok(chains.length > 0, `${loc}: the log has no superseded decision, so the chain below checks nothing`);
    assert.equal(chains.length, (src.match(/^@superseded-by /gm) ?? []).length, `${loc}: a @superseded-by line sits where the chain check does not look`);
    for (const m of chains) {
      const [, old, next] = m;
      assert.match(html, new RegExp(`<article class="adr anchor-target is-superseded" id="${old}">(?:(?!</article>)[\\s\\S])*?<span class="chip adr-chip">${chip}</span><span>${byShort} <a href="#${next}">`), `${loc}: #${old} does not point to #${next}`);
      assert.match(html, new RegExp(`<article class="adr anchor-target" id="${next}">(?:(?!</article>)[\\s\\S])*?${replaces} <a href="#${old}">`), `${loc}: #${next} does not point back to #${old}`);
      assert.match(md, new RegExp(`${by} \\[[^\\]]+\\]\\(/docs/${loc}/decisions/#${next}\\)`), `${loc}: the Markdown copy loses the chain`);
    }
  }
});

const log = (...entries) => entries.map(([slug, lines = []]) => `## Decision ${slug} {#${slug}}\n\n${lines.join("\n")}\n\nText.\n`).join("\n");

test("a broken decision chain stops the build with a message that names it", () => {
  assert.doesNotThrow(() => decisionLog(log(["a", ["@superseded-by b"]], ["b", ["@supersedes a", "@ruled-out A."]])));
  const cases = [
    [log(["a", ["@superseded-by z"]]), /#a is superseded by #z, which does not exist/],
    [log(["a", ["@superseded-by b"]], ["b", ["@ruled-out A."]]), /#b has to say @supersedes a/],
    [log(["b", ["@supersedes a", "@ruled-out A."]], ["a", ["@superseded-by b"]]), /#a is superseded by #b, which has to come after it/],
    [log(["a", ["@superseded-by b"]], ["b", ["@supersedes a"]]), /#b replaces #a, so it has to say what it ruled out/],
    [log(["b", ["@supersedes a", "@ruled-out A."]], ["a"]), /#b supersedes #a, which has to say @superseded-by b/],
    [log(["a", ["@ruled-out A.", "@ruled-out B."]]), /#a has more than one @ruled-out/],
    [log(["a", ["@ruled-out"]]), /#a has an empty @ruled-out/],
    [log(["a"], ["a"]), /two decisions share a slug/],
  ];
  for (const [body, message] of cases) assert.throws(() => decisionLog(body), message);
});

test("a fenced code block reaches the Markdown copy byte for byte, while the same syntax outside it is rewritten", () => {
  const fence = ["```html", "<div class=\"x\">", "  <span>kept</span>", "</div>", "@figure flow", ":::note Inside", "[a](decision:b)", "## Heading {#h}", "", "", "", "```"];
  const body = ["Intro with [a link](decision:b).", "", ...fence, "", "@figure flow", "", ":::note Outside", "Body.", ":::", "", "## Heading {#h}"].join("\n");
  const md = toMarkdown({ title: "T", lead: "L", body, resolve: (target) => ({ href: `/docs/en/${target.replace(":", "/")}` }), figure: (id) => `![${id}](/f/${id}.svg)` });
  assert.ok(md.includes(fence.join("\n")), `the fence was changed:\n${md}`);
  assert.ok(md.includes("Intro with [a link](/docs/en/decision/b)."));
  assert.ok(md.includes("\n![flow](/f/flow.svg)\n"));
  assert.ok(md.includes("\n> **Outside**\n>\n> Body.\n"));
  assert.ok(md.endsWith("\n## Heading\n"));
});

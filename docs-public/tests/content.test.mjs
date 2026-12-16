import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync, readdirSync, statSync, existsSync } from "node:fs";
import { join, relative } from "node:path";
import { createHash } from "node:crypto";
import { PUBLIC, buildInto, textFiles, walk } from "./helpers.mjs";
import { parseFrontmatter, hashSource, REPO } from "../build/lib/util.mjs";
import { splitSections } from "../build/lib/md.mjs";

const CONTENT = join(PUBLIC, "content");
const files = (loc) => walk(join(CONTENT, loc)).map((f) => relative(join(CONTENT, loc), f));
const read = (loc, f) => parseFrontmatter(readFileSync(join(CONTENT, loc, f), "utf8"), `${loc}/${f}`);

const DENIED_WORD_HASHES = new Set([
  "d7636f263b7a8893d2412b7c7f435a6ac2027a6633356297921518eddf3af794",
  "fc51faad8db3c20edb316633958a93877f75496308e33f3ac0876bf4577ae313",
]);

const deniedWord = (text) =>
  (text.toLowerCase().match(/[a-z]+/g) ?? []).find((w) => DENIED_WORD_HASHES.has(createHash("sha256").update(w).digest("hex")));

const DENY = [
  [{ exec: (text) => { const w = deniedWord(text); return w ? [w] : null; } }, "company or vendor name"],
  [/interview/i, "interview"],
  [/entrevista/i, "entrevista"],
  [/\bjob (description|fit|offer|spec|posting)\b/i, "job description"],
  [/descri[cç][aã]o da vaga|vaga de emprego|\bvaga fintech\b/i, "job description (pt)"],
  [/recruit(er|ment)|recrutador/i, "recruiter"],
  [/\bCTO\b/, "role title"],
  [/what to say|what not to claim|o que dizer|o que n[aã]o afirmar/i, "coaching text"],
  [/JOB-FIT|VAGA-FINTECH|ENTREVISTA|INTERVIEW-EN/, "study or interview file name"],
  [/—/, "em dash"],
  [/ -- /, "double hyphen used as a dash"],
  [/(?<![\w-])lab-[a-z0-9]/, "demo password pattern"],
  [/demo-password/i, "demo password"],
  [/AKIA[0-9A-Z]{16}/, "cloud key"],
  [/-----BEGIN [A-Z ]*PRIVATE KEY-----/, "private key"],
  [/\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}/, "JWT"],
  [/\b(sk|rk)_(live|test)_[A-Za-z0-9]{8,}/, "payment key"],
  [/whsec_[A-Za-z0-9]{8,}/, "webhook secret"],
  [/ghp_[A-Za-z0-9]{20,}/, "GitHub token"],
  [/\b(integrated|integrada?|integrado) (with|com) (Stripe|Plaid)/i, "overclaim"],
  [/\b(password|senha)\s*[:=]\s*["'`]?[A-Za-z0-9!@#$%^&*._-]{6,}/i, "credential assignment"],
  [/\/estudo|study edition|edi[cç][aã]o de estudo/i, "link to the study edition"],
];

test("the content has no denied terms, dashes or secret-looking strings", () => {
  const bad = [];
  for (const f of textFiles(CONTENT)) {
    const text = readFileSync(f, "utf8");
    for (const [re, why] of DENY) {
      const m = re.exec(text);
      if (m) bad.push(`${relative(PUBLIC, f)}: ${why} ("${m[0]}")`);
    }
  }
  assert.deepEqual(bad, []);
});

test("the build output has no denied terms either", () => {
  const out = buildInto();
  const bad = [];
  for (const f of walk(out).filter((x) => /\.(html|json|css|js|md|txt)$/.test(x) && !/scalar\.js$/.test(x) && !/openapi\//.test(x))) {
    const text = readFileSync(f, "utf8");
    for (const [re, why] of DENY) {
      if (why === "credential assignment") continue;
      const m = re.exec(text);
      if (m) bad.push(`${relative(out, f)}: ${why} ("${m[0]}")`);
    }
  }
  assert.deepEqual(bad, []);
});

test("the OpenAPI copies are free of dashes and study links", () => {
  const out = buildInto();
  const bad = [];
  for (const f of walk(join(out, "assets/openapi"))) {
    const text = readFileSync(f, "utf8");
    if (/—/.test(text)) bad.push(`${relative(out, f)}: em dash`);
    if (/\/estudo|study edition|docs-site|diagram gallery/i.test(text)) bad.push(`${relative(out, f)}: study link`);
  }
  assert.deepEqual(bad, []);
});

test("English and Portuguese have the same pages, ids, sources and structure", () => {
  const en = files("en");
  const pt = files("pt");
  assert.deepEqual(pt, en, "the two languages must have the same files");
  for (const f of en) {
    const a = read("en", f);
    const b = read("pt", f);
    const keys = (d) => Object.keys(d).sort();
    assert.deepEqual(keys(b.data), keys(a.data), `${f}: frontmatter keys differ`);
    for (const k of ["sources", "diagram", "icon", "image", "phase"]) assert.deepEqual(b.data[k], a.data[k], `${f}: ${k} differs between languages`);
    const targets = (d) => (d.links ?? []).map((l) => l.split("|").pop().trim());
    assert.deepEqual(targets(b.data), targets(a.data), `${f}: link targets differ`);
    assert.ok(a.data.title && b.data.title && a.data.lead && b.data.lead, `${f}: title and lead are required`);
    const count = (body, re) => (body.match(re) ?? []).length;
    assert.equal(count(b.body, /^```/gm), count(a.body, /^```/gm), `${f}: code fences differ`);
    assert.equal(count(b.body, /^## /gm), count(a.body, /^## /gm), `${f}: section count differs`);
    assert.equal(count(b.body, /^@(example|operations)/gm), count(a.body, /^@(example|operations)/gm), `${f}: directives differ`);
    const chain = (body) => [...body.matchAll(/^@(supersedes|superseded-by) ([\w-]+)$/gm)].map((m) => `${m[1]} ${m[2]}`);
    assert.deepEqual(chain(b.body), chain(a.body), `${f}: superseded decisions differ`);
    assert.equal(count(b.body, /^@ruled-out /gm), count(a.body, /^@ruled-out /gm), `${f}: ruled-out lines differ`);
    const figures = (body) => [...body.matchAll(/^@figure ([\w-]+)$/gm)].map((m) => m[1]);
    assert.deepEqual(figures(b.body), figures(a.body), `${f}: figures differ`);
    assert.equal(count(b.body, /^:::box /gm), count(a.body, /^:::box /gm), `${f}: boxes differ`);
    assert.equal(count(b.body, /\]\((step|area|decision):/g), count(a.body, /\]\((step|area|decision):/g), `${f}: internal links differ`);
    const ids = (body) => [...body.matchAll(/\{#([\w-]+)\}/g)].map((m) => m[1]);
    assert.deepEqual(ids(b.body), ids(a.body), `${f}: heading ids differ`);
    if (f === "updates.md") {
      const heads = (body) => splitSections(body, 2).sections.map((s) => s.heading.split("|").slice(0, 2).map((x) => x.trim()).join("|"));
      assert.deepEqual(heads(b.body), heads(a.body), "updates.md: dates or areas differ");
    }
  }
});

test("every page declares sources that exist, and a title and lead", () => {
  for (const loc of ["en", "pt"]) {
    for (const f of files(loc)) {
      const { data } = read(loc, f);
      const sources = Array.isArray(data.sources) ? data.sources : [];
      assert.ok(sources.length > 0, `${loc}/${f}: declare at least one source`);
      for (const s of sources) assert.ok(existsSync(join(REPO, s)) && hashSource(s), `${loc}/${f}: source does not exist: ${s}`);
    }
  }
});

test("the Portuguese text keeps its accents", () => {
  const need = [["tour/6-reliability.md", /Confiabilidade/], ["tour/5-tenants-and-the-bank-port.md", /não está construído/], ["decisions.md", /Decisão/], ["areas/identity.md", /Identidade/]];
  for (const [f, re] of need) assert.match(read("pt", f).body + read("pt", f).data.title, re, `${f} lost its accents`);
  const unaccented = /\b(configuracao|autenticacao|nao esta|decisao|seguranca|transferencia|conciliacao|replicacao|projecoes|execucao)\b/i;
  for (const f of files("pt")) assert.doesNotMatch(parseFrontmatter(readFileSync(join(CONTENT, "pt", f), "utf8")).body, unaccented, `${f}: a word is missing its accent`);
});

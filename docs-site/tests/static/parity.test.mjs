import assert from "node:assert/strict";
import { existsSync, readFileSync, readdirSync, statSync } from "node:fs";
import { join } from "node:path";
import test from "node:test";
import { REPO, SITE, locales, manifest, readJson, stringsOf } from "../../scripts/lib.mjs";
import { operationsOf } from "../../scripts/openapi-merge.mjs";

const docIds = Object.keys(manifest.pages);
const dirOf = { "pt-BR": join(SITE, ".generated/docs"), en: join(SITE, "i18n/en/docusaurus-plugin-content-docs/current") };

test("every guide exists in both languages", () => {
  for (const id of docIds) {
    for (const locale of locales) assert.ok(existsSync(join(dirOf[locale], `${id}.md`)) || existsSync(join(dirOf[locale], `${id}.mdx`)), `${locale} is missing the page ${id}`);
  }
  for (const locale of locales) {
    const present = readdirSync(dirOf[locale]).filter((f) => /\.mdx?$/.test(f)).map((f) => f.replace(/\.mdx?$/, "")).sort();
    assert.deepEqual(present, [...docIds].sort(), `${locale} has pages that are not in the manifest, or lacks some`);
  }
});

test("the translated guides keep the structure of the source", () => {
  const count = (text, re) => (text.match(re) ?? []).length;
  for (const [id, page] of Object.entries(manifest.pages)) {
    if (page.kind !== "doc") continue;
    const pt = readFileSync(join(dirOf["pt-BR"], `${id}.md`), "utf8");
    const en = readFileSync(join(dirOf.en, `${id}.md`), "utf8");
    assert.equal(count(en, /^#{1,6} /gm), count(pt, /^#{1,6} /gm), `${id}: heading count differs`);
    assert.equal(count(en, /^```/gm), count(pt, /^```/gm), `${id}: code fence count differs`);
    assert.equal(count(en, /\]\(/g), count(pt, /\]\(/g), `${id}: link count differs`);
  }
});

test("the hand written pages carry the same code in both languages", () => {
  const blocks = (text) => [...text.matchAll(/^```(\w+) ?([^\n]*)\n([\s\S]*?)^```/gm)].map((m) => `${m[1]} ${m[2]}\n${m[3]}`);
  for (const [id, page] of Object.entries(manifest.pages)) {
    if (page.kind !== "hand") continue;
    const read = (locale) => {
      const file = ["mdx", "md"].map((e) => join(SITE, "content", locale, `${id}.${e}`)).find(existsSync);
      assert.ok(file, `${locale} lacks the hand written page ${id}`);
      return blocks(readFileSync(file, "utf8"));
    };
    const pt = read("pt-BR");
    const en = read("en");
    assert.deepEqual(en, pt, `${id}: code blocks differ between languages`);
  }
});

test("every operation of every contract is described in both languages", () => {
  for (const service of manifest.services) {
    const contract = readJson(join(REPO, "contracts/openapi", `${service}.json`));
    const ids = operationsOf(contract).map((o) => o.operation.operationId).sort();
    const overlays = Object.fromEntries(locales.map((l) => [l, readJson(join(SITE, "openapi-i18n", l, `${service}.json`))]));
    for (const locale of locales) {
      assert.deepEqual(Object.keys(overlays[locale].operations).sort(), ids, `${locale}/${service}: operations differ from the contract`);
      for (const [id, text] of Object.entries(overlays[locale].operations)) {
        assert.ok(text.summary?.trim() && text.description?.trim(), `${locale}/${service}.${id}: empty text`);
      }
      assert.deepEqual(Object.keys(overlays[locale].tags).sort(), (contract.tags ?? []).map((t) => t.name).sort(), `${locale}/${service}: tags differ`);
      assert.ok(overlays[locale].info.title && overlays[locale].info.description, `${locale}/${service}: info missing`);
    }
    for (const id of ids) {
      const pt = overlays["pt-BR"].operations[id];
      const en = overlays.en.operations[id];
      assert.notEqual(pt.summary, en.summary, `${service}.${id}: the Portuguese summary is a copy of the English one`);
      assert.notEqual(pt.description, en.description, `${service}.${id}: the Portuguese description is a copy of the English one`);
    }
  }
});

test("no description says a token is not needed where the contract declares Bearer", () => {
  const denial = { en: /\bno Bearer\b|\b(does not|doesn't) (need|require|declare) a Bearer\b/i, "pt-BR": /\b(não|nem) (declara|exige|pede)\b[^.]*\bBearer\b|\bdispensa\b[^.]*\bBearer\b/i };
  const wrong = [];
  for (const service of manifest.services) {
    const contract = readJson(join(REPO, "contracts/openapi", `${service}.json`));
    const operations = operationsOf(contract).map((o) => o.operation);
    const bearer = (operation) => (operation.security ?? contract.security ?? []).some((requirement) => "Bearer" in requirement);
    for (const locale of locales) {
      const overlay = readJson(join(SITE, "openapi-i18n", locale, `${service}.json`));
      for (const operation of operations.filter(bearer)) {
        if (denial[locale].test(overlay.operations[operation.operationId].description)) wrong.push(`${locale}/${service}.${operation.operationId}`);
      }
      if (operations.length > 0 && operations.every(bearer) && denial[locale].test(overlay.info.description)) wrong.push(`${locale}/${service} (info)`);
    }
  }
  assert.deepEqual(wrong, [], "these texts deny the Bearer requirement the contract declares; describe the token the endpoint really needs");
});

test("every English string of the contracts has a Portuguese translation", () => {
  const found = new Set();
  const walk = (x) => {
    if (Array.isArray(x)) x.forEach(walk);
    else if (x && typeof x === "object") {
      for (const [k, v] of Object.entries(x)) {
        if ((k === "description" || k === "summary") && typeof v === "string") found.add(v);
        else walk(v);
      }
    }
  };
  for (const service of manifest.services) walk(readJson(join(REPO, "contracts/openapi", `${service}.json`)));
  const pt = stringsOf("pt-BR");
  const en = stringsOf("en");
  assert.deepEqual(Object.keys(pt).sort(), Object.keys(en).sort(), "the string tables of the two languages have different keys");
  for (const text of found) {
    assert.ok(text in pt, `no Portuguese translation for: ${text}`);
    if (text.length > 6 && !/^(OK|Not Found)$/.test(text)) assert.notEqual(pt[text], text, `the Portuguese translation is a copy: ${text}`);
  }
});

test("the Portuguese texts have no accent left out", () => {
  const wrong = /\b(nao|voce|voces|informacao|operacao|autenticacao|sessao|conexao|configuracao|confirmacao|transferencia|saida|usuario|numero|codigo|endereco|obrigatorio|servico|servicos|excecao|validacao|criacao|aprovacao)\b/i;
  const files = [];
  const walk = (dir) => {
    for (const name of readdirSync(dir)) {
      const path = join(dir, name);
      if (statSync(path).isDirectory()) walk(path);
      else if (/\.(md|json)$/.test(name)) files.push(path);
    }
  };
  walk(join(SITE, "openapi-i18n/pt-BR"));
  walk(join(SITE, "content/pt-BR"));
  for (const file of files) {
    const hit = wrong.exec(readFileSync(file, "utf8").replace(/`[^`]*`/g, "").replace(/\]\([^)]*\)/g, "]"));
    assert.equal(hit, null, `${file}: "${hit?.[0]}" is missing its accent`);
  }
});

test("no em dash in anything this site owns", () => {
  const roots = ["content", "openapi-i18n", "openapi-examples", "translations", "scripts", "tests", "src", "deploy", "README.md", "Dockerfile"];
  const bad = [];
  const walk = (path) => {
    if (!existsSync(path) || /\.venv|node_modules/.test(path)) return;
    if (statSync(path).isDirectory()) return readdirSync(path).forEach((n) => walk(join(path, n)));
    if (readFileSync(path, "utf8").includes(String.fromCharCode(0x2014))) bad.push(path);
  };
  roots.forEach((r) => walk(join(SITE, r)));
  assert.deepEqual(bad, []);
});

test("the built site has the same routes for each guide in both languages", { skip: !existsSync(join(SITE, "build/en")) && "build first" }, () => {
  for (const [id, page] of Object.entries(manifest.pages)) {
    const route = () => (id === "intro" ? "index" : id);
    assert.ok(existsSync(join(SITE, "build", `${route("pt-BR")}.html`)), `pt-BR build lacks ${id}`);
    assert.ok(existsSync(join(SITE, "build/en", `${route("en")}.html`)), `en build lacks ${id}`);
  }
  assert.ok(existsSync(join(SITE, "build/api.html")) && existsSync(join(SITE, "build/en/api.html")));
});

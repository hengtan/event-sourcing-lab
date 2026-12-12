import assert from "node:assert/strict";
import { existsSync, readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import test from "node:test";
import { REPO, SITE, locales, manifest, readJson } from "../../scripts/lib.mjs";

const stems = (dir, ext) => readdirSync(join(REPO, dir)).filter((f) => f.endsWith(ext)).map((f) => f.slice(0, -ext.length)).sort();
const svgs = stems("docs/diagramas", ".svg").filter((n) => !n.endsWith(".pt"));
const dirOf = { "pt-BR": join(SITE, ".generated/docs"), en: join(SITE, "i18n/en/docusaurus-plugin-content-docs/current") };

test("every diagram a guide embeds exists as PNG and as SVG", () => {
  const seen = new Set();
  for (const file of readdirSync(join(REPO, "docs")).filter((f) => f.endsWith(".md"))) {
    const text = readFileSync(join(REPO, "docs", file), "utf8");
    for (const [, name, ext] of text.matchAll(/imagens\/diagramas\/([\w-]+?)(?:\.pt)?\.(png|svg)/g)) {
      seen.add(name);
      assert.ok(existsSync(join(REPO, "docs/imagens/diagramas", `${name}.png`)), `${file} embeds ${name}.png which does not exist`);
      assert.ok(existsSync(join(REPO, "docs/diagramas", `${name}.svg`)), `${file} embeds ${name} but there is no SVG source`);
    }
  }
  assert.ok(seen.size >= 5, "expected the guides to embed several diagrams");
});

test("every SVG has a PNG next to the other images", () => {
  assert.deepEqual(svgs.filter((n) => !existsSync(join(REPO, "docs/imagens/diagramas", `${n}.png`))), []);
});

test("the gallery lists every diagram in docs/diagramas in both languages, with a description", () => {
  const meta = readJson(join(SITE, "content/diagrams.json"));
  for (const locale of locales) {
    const page = readFileSync(join(dirOf[locale], "diagrams.mdx"), "utf8");
    for (const name of svgs.filter((n) => n !== "icons")) {
      assert.ok(meta[name]?.title?.[locale] && meta[name]?.text?.[locale], `${locale}: no description for ${name}`);
      assert.ok(page.includes(`{#${name}}`), `${locale} gallery does not list ${name}`);
      assert.ok(page.includes(`img/diagramas/${locale === "pt-BR" ? `${name}.pt` : name}.svg`), `${locale} gallery does not show the SVG of ${name}`);
    }
    assert.ok(page.includes("{#icons}") && page.includes("<IconGrid />"), `${locale} gallery lacks the icon catalog`);
    assert.ok(existsSync(join(dirOf[locale], "img/diagramas/icons.svg")));
  }
  assert.deepEqual(Object.keys(meta).filter((n) => !svgs.includes(n)), [], "content/diagrams.json names a diagram that no longer exists");
});

test("the Portuguese gallery shows the Portuguese version of each diagram", () => {
  const page = readFileSync(join(dirOf["pt-BR"], "diagrams.mdx"), "utf8");
  assert.match(page, /img\/diagramas\/system-overview\.pt\.svg/);
  assert.doesNotMatch(page, /apenas em inglês/);
});

test("every icon of tools/docs-visual is in the catalog and ships with the site", () => {
  const icons = stems("tools/docs-visual/icones", ".svg");
  assert.ok(icons.length >= 40);
  assert.deepEqual(readJson(join(SITE, "src/generated/icons.json")), icons);
  for (const name of icons) assert.ok(existsSync(join(SITE, "static/icones", `${name}.svg`)));
  const used = [...readFileSync(join(SITE, "content/en/intro.mdx"), "utf8").matchAll(/icon="([\w-]+)"/g)].map((m) => m[1]);
  for (const name of [...used, ...Object.values(readJson(join(SITE, "content/diagrams.json"))).map((d) => d.icon)]) assert.ok(icons.includes(name), `unknown icon ${name}`);
});

test("the API reference links each tag to diagrams that exist in the built gallery", { skip: !existsSync(join(SITE, "build/diagrams.html")) && "build first" }, () => {
  const html = { "pt-BR": readFileSync(join(SITE, "build/diagrams.html"), "utf8"), en: readFileSync(join(SITE, "build/en/diagrams.html"), "utf8") };
  const links = readJson(join(SITE, "content/diagram-links.json"));
  let checked = 0;
  for (const locale of locales) {
    for (const service of manifest.services) {
      const spec = readJson(join(SITE, "static/openapi", locale, `${service}.json`));
      for (const tag of spec.tags) {
        const wanted = links[service]?.[tag.name] ?? [];
        for (const id of wanted) {
          assert.ok(tag.description.includes(`diagrams#${id}`), `${locale}/${service}/${tag.name} does not link ${id}`);
          assert.ok(html[locale].includes(`id="${id}"`), `${locale}: the gallery has no anchor ${id}`);
          checked++;
        }
      }
    }
  }
  assert.ok(checked >= 20);
});

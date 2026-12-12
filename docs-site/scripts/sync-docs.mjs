import { copyFileSync, existsSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from "node:fs";
import { basename, join } from "node:path";
import { REPO, SITE, locales, manifest, readJson, sha } from "./lib.mjs";

const GEN = join(SITE, ".generated");
const out = {
  "pt-BR": join(GEN, "docs"),
  en: join(SITE, "i18n/en/docusaurus-plugin-content-docs/current"),
};
const sources = new Map(Object.entries(manifest.pages).filter(([, p]) => p.kind === "doc").map(([id, p]) => [p.source, id]));
const docsDir = join(REPO, "docs");
const images = new Set();

rmSync(GEN, { recursive: true, force: true });
rmSync(join(SITE, "i18n"), { recursive: true, force: true });
for (const dir of Object.values(out)) mkdirSync(join(dir, "img"), { recursive: true });

function transform(text, locale) {
  const lines = text.split("\n");
  while (lines.length && (lines[0].startsWith("<img") || lines[0].trim() === "")) lines.shift();
  let body = lines.filter((line) => !/^<img [^>]*src="\.\.\/assets\//.test(line)).join("\n");
  body = body.replace(/\]\(([^)\s]+?)(#[^)\s]*)?\)/g, (all, target, hash = "") => {
    if (/^(https?:|mailto:|#|\/[a-z])/.test(target)) return all;
    if (/^img\//.test(target)) return all;
    const img = /^(?:\.\/)?imagens\/(.+)$/.exec(target);
    if (img) {
      images.add(img[1]);
      return `](img/${basename(img[1])}${hash})`;
    }
    const own = /^\.\/([a-z-]+)\.md$/.exec(target);
    if (own && manifest.pages[own[1]]) return all;
    const doc = sources.get(basename(target));
    if (doc && !target.includes("/")) return `](./${doc}.md${hash})`;
    const path = join("docs", target).replace(/\\/g, "/");
    const clean = path.split("/").reduce((acc, part) => (part === ".." ? acc.slice(0, -1) : part === "." ? acc : [...acc, part]), []).join("/");
    return `](${manifest.repo}/blob/main/${clean}${hash})`;
  });
  return body;
}

function frontMatter(id, locale, extra = {}) {
  const page = manifest.pages[id];
  const order = manifest.groups.flatMap((g) => g.pages).indexOf(id) + 1;
  const fm = { id, slug: id === "intro" ? "/" : `/${id}`, sidebar_label: page.label[locale], sidebar_position: order, ...extra };
  return `---\n${Object.entries(fm).map(([k, v]) => `${k}: ${JSON.stringify(v)}`).join("\n")}\n---\n\n`;
}


const diagramMeta = readJson(join(SITE, "content/diagrams.json"));
const diagramSources = readdirSync(join(docsDir, "diagramas")).filter((f) => f.endsWith(".svg") && !f.endsWith(".pt.svg") && f !== "icons.svg" && f !== "icons.pt.svg").map((f) => f.replace(/\.svg$/, ""));
const order = Object.keys(diagramMeta);
diagramSources.sort((a, b) => order.indexOf(a) - order.indexOf(b));
const unknown = diagramSources.filter((n) => !diagramMeta[n]);
if (unknown.length) {
  console.error(`diagrams without an entry in content/diagrams.json: ${unknown.join(", ")}`);
  process.exit(1);
}

const galleryText = {
  "pt-BR": {
    title: "Diagramas",
    intro: "Os diagramas do projeto, gerados a partir de descrições em JSON com os ícones e as cores do console web. Clique na imagem para abrir o SVG em tela cheia e dar zoom sem perder nitidez.",
    icons: "Catálogo de ícones",
    iconsText: "Os ícones usados nos diagramas e neste portal.",
    all: "Todos os ícones",
    open: "Abrir o SVG",
    png: "PNG",
  },
  en: {
    title: "Diagrams",
    intro: "The diagrams of the project, generated from JSON descriptions with the icons and colors of the web console. Click an image to open the SVG full screen and zoom without losing sharpness.",
    note: "",
    icons: "Icon catalog",
    iconsText: "The icons used in the diagrams and in this portal.",
    all: "All icons",
    open: "Open the SVG",
    png: "PNG",
  },
};

function galleryPage(locale) {
  const t = galleryText[locale];
  const parts = [`# ${t.title}`, "", t.intro, ""];
  if (t.note) parts.push(`:::note\n${t.note}\n:::`, "");
  for (const name of diagramSources) {
    const d = diagramMeta[name];
    const file = locale === "pt-BR" ? `${name}.pt` : name;
    parts.push(`## ${d.title[locale]} {#${name}}`, "", d.text[locale], "", `[![${d.title[locale]}](img/diagramas/${file}.svg)](img/diagramas/${file}.svg)`, "", `[${t.open}](img/diagramas/${file}.svg), [${t.png}](img/diagramas/${file}.png)`, "");
  }
  parts.push(`## ${t.icons} {#icons}`, "", t.iconsText, "", `import IconGrid from "@site/src/components/IconGrid.js";`, "", "<IconGrid />", "", `[${t.open}](img/diagramas/icons.svg), [${t.png}](img/diagramas/icons.png)`, "");
  return parts.join("\n");
}

const iconsDir = join(REPO, "tools/docs-visual/icones");
const iconNames = readdirSync(iconsDir).filter((f) => f.endsWith(".svg")).map((f) => f.replace(/\.svg$/, "")).sort();
mkdirSync(join(SITE, "static/icones"), { recursive: true });
mkdirSync(join(SITE, "src/generated"), { recursive: true });
for (const name of iconNames) copyFileSync(join(iconsDir, `${name}.svg`), join(SITE, "static/icones", `${name}.svg`));
writeFileSync(join(SITE, "src/generated/icons.json"), JSON.stringify(iconNames));

for (const dir of Object.values(out)) {
  mkdirSync(join(dir, "img/diagramas"), { recursive: true });
  for (const name of [...diagramSources, ...diagramSources.map((n) => `${n}.pt`), "icons", "icons.pt"]) {
    copyFileSync(join(docsDir, "diagramas", `${name}.svg`), join(dir, "img/diagramas", `${name}.svg`));
    if (existsSync(join(docsDir, "imagens/diagramas", `${name}.png`))) copyFileSync(join(docsDir, "imagens/diagramas", `${name}.png`), join(dir, "img/diagramas", `${name}.png`));
    else {
      console.error(`missing PNG for the diagram ${name}`);
      process.exitCode = 1;
    }
  }
}

const stamps = existsSync(join(SITE, "translations/en/sources.json")) ? readJson(join(SITE, "translations/en/sources.json")) : {};
const stale = [];

for (const [id, page] of Object.entries(manifest.pages)) {
  for (const locale of locales) {
    let body;
    let extra = {};
    let pageExt = "md";
    if (page.kind === "doc") {
      if (locale === "pt-BR") {
        body = readFileSync(join(docsDir, page.source), "utf8");
        extra = { custom_edit_url: `${manifest.repo}/edit/main/docs/${page.source}` };
      } else {
        const file = join(SITE, "translations/en", `${id}.md`);
        if (!existsSync(file)) {
          console.error(`missing English translation: ${file}`);
          process.exitCode = 1;
          continue;
        }
        body = readFileSync(file, "utf8");
        extra = { custom_edit_url: `${manifest.repo}/edit/main/docs-site/translations/en/${id}.md` };
        const current = await sha(readFileSync(join(docsDir, page.source), "utf8"));
        if (stamps[id] !== current) stale.push(id);
      }
    } else {
      const ext = existsSync(join(SITE, "content", locale, `${id}.mdx`)) ? "mdx" : "md";
      const file = join(SITE, "content", locale, `${id}.${ext}`);
      pageExt = page.kind === "generated" ? "mdx" : ext;
      if (page.kind === "generated") {
        body = galleryPage(locale);
        extra = {};
      } else if (!existsSync(file)) {
        console.error(`missing ${locale} page: ${file}`);
        process.exitCode = 1;
        continue;
      }
      else {
        body = readFileSync(file, "utf8");
        extra = { custom_edit_url: `${manifest.repo}/edit/main/docs-site/content/${locale}/${id}.${ext}` };
      }
    }
    writeFileSync(join(out[locale], `${id}.${pageExt}`), frontMatter(id, locale, extra) + transform(body, locale));
  }
}

for (const name of images) {
  const from = join(docsDir, "imagens", name);
  if (!existsSync(from)) {
    console.error(`missing image referenced by the docs: ${from}`);
    process.exitCode = 1;
    continue;
  }
  for (const dir of Object.values(out)) copyFileSync(from, join(dir, "img", basename(name)));
}

const group = (g, locale) => ({ type: "category", label: g.label["pt-BR"], collapsed: false, items: g.pages });
writeFileSync(join(GEN, "sidebars.json"), JSON.stringify({ docs: manifest.groups.map((g) => group(g)) }, null, 2));

const categories = Object.fromEntries(manifest.groups.map((g) => [`sidebar.docs.category.${g.label["pt-BR"]}`, { message: g.label.en, description: `Sidebar category ${g.id}` }]));
const enDir = join(SITE, "i18n/en/docusaurus-plugin-content-docs");
writeFileSync(join(enDir, "current.json"), JSON.stringify({ "version.label": { message: "Next", description: "The label for version current" }, ...categories }, null, 2));

const nav = {
  "pt-BR": { guides: "Guias", api: "Referência da API", github: "GitHub" },
  en: { guides: "Guides", api: "API reference", github: "GitHub" },
};
for (const locale of locales) {
  const dir = join(SITE, "i18n", locale, "docusaurus-theme-classic");
  mkdirSync(dir, { recursive: true });
  writeFileSync(join(dir, "navbar.json"), JSON.stringify({ "item.label.Guias": { message: nav[locale].guides }, "item.label.Referência da API": { message: nav[locale].api } }, null, 2));
  writeFileSync(join(dir, "footer.json"), JSON.stringify({ "copyright": { message: locale === "en" ? "Event Sourcing Lab. Built with Docusaurus and Scalar." : "Event Sourcing Lab. Feito com Docusaurus e Scalar." } }, null, 2));
}

if (stale.length) console.warn(`English translation older than its Portuguese source: ${stale.join(", ")} (run npm run i18n:stamp after reviewing)`);
console.log(`synced ${Object.keys(manifest.pages).length} pages x ${locales.length} locales, ${images.size} images`);

mkdirSync(join(SITE, "static/vendor/scalar"), { recursive: true });
copyFileSync(join(SITE, "node_modules/@scalar/api-reference/dist/browser/standalone.js"), join(SITE, "static/vendor/scalar/standalone.js"));

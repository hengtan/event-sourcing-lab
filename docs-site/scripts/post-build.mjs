import { writeFileSync } from "node:fs";
import { join } from "node:path";
import { SITE, locales, manifest } from "./lib.mjs";
import { mergeSpec, operationsOf } from "./openapi-merge.mjs";

const base = (process.env.DOCS_BASE_URL ?? "/docs/").replace(/\/?$/, "/");
const origin = (process.env.DOCS_URL ?? "https://lab.mocktstudio.com").replace(/\/$/, "");
const prefix = (locale) => `${origin}${base}${locale === "en" ? "en/" : ""}`;
const index = { generatedFrom: "docs-site/scripts/post-build.mjs", locales: {} };
const intro = {
  "pt-BR": "Laboratório em .NET 9 de um sistema financeiro event-sourced. Guias de arquitetura e segurança e a referência das APIs, em português e inglês.",
  en: "A .NET 9 lab of an event-sourced financial system. Architecture and security guides and the API reference, in Portuguese and English.",
};

for (const locale of locales) {
  const guides = Object.entries(manifest.pages).map(([id, page]) => ({ id, title: page.label[locale], url: `${prefix(locale)}${id === "intro" ? "" : id}` }));
  const apis = manifest.services.map((service) => {
    const { spec } = mergeSpec(service, locale);
    return {
      service,
      title: spec.info.title,
      openapi: `${prefix(locale)}openapi/${locale}/${service}.json`.replace(`${base}${locale === "en" ? "en/" : ""}openapi`, `${base}openapi`),
      operations: operationsOf(spec).map(({ path, method, operation }) => ({ id: operation.operationId, method: method.toUpperCase(), path, summary: operation.summary })),
    };
  });
  index.locales[locale] = { guides, apis };
  const lines = [`# Event Sourcing Lab`, "", `> ${intro[locale]}`, "", locale === "en" ? "## Guides" : "## Guias", ...guides.map((g) => `- [${g.title}](${g.url})`), "", locale === "en" ? "## API contracts (OpenAPI 3)" : "## Contratos da API (OpenAPI 3)", ...apis.map((a) => `- [${a.title}](${a.openapi}): ${a.operations.length} ${locale === "en" ? "operations" : "operações"}`), ""];
  writeFileSync(join(SITE, "build", locale === "en" ? "en/llms.txt" : "llms.txt"), lines.join("\n"));
}
writeFileSync(join(SITE, "build/docs-index.json"), JSON.stringify(index, null, 2));
console.log("wrote llms.txt, en/llms.txt and docs-index.json");

const { createHash } = await import("node:crypto");
const { readdirSync, readFileSync, statSync } = await import("node:fs");
const hashes = new Set();
const walk = (dir) => {
  for (const name of readdirSync(dir)) {
    const path = join(dir, name);
    if (statSync(path).isDirectory()) walk(path);
    else if (name.endsWith(".html")) {
      for (const [, attrs, code] of readFileSync(path, "utf8").matchAll(/<script([^>]*)>([\s\S]*?)<\/script>/g)) {
        if (!/\ssrc=/.test(attrs) && !/type="application\/(ld\+)?json"/.test(attrs)) hashes.add(`'sha256-${createHash("sha256").update(code).digest("base64")}'`);
      }
    }
  }
};
walk(join(SITE, "build"));
const csp = ["default-src 'self'", `script-src 'self' ${[...hashes].sort().join(" ")}`, "style-src 'self' 'unsafe-inline'", "img-src 'self' data: blob:", "font-src 'self' data:", "connect-src 'self'", "worker-src 'self' blob:", "frame-src 'none'", "object-src 'none'", "base-uri 'none'", "form-action 'self'", "frame-ancestors 'none'"].join("; ");
writeFileSync(join(SITE, "build/csp.txt"), csp);
writeFileSync(join(SITE, "build/edge-snippet.caddy"), `@docs path /docs /docs/*\nhandle @docs {\n\theader Content-Security-Policy "${csp}"\n\treverse_proxy docs:8080\n}\n`);
console.log(`wrote csp.txt and edge-snippet.caddy with ${hashes.size} inline script hashes`);

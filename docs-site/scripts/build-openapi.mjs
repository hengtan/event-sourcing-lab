import { mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { SITE, locales, manifest } from "./lib.mjs";
import { mergeSpec } from "./openapi-merge.mjs";

let failed = false;
const index = {};
for (const locale of locales) {
  const dir = join(SITE, "static/openapi", locale);
  mkdirSync(dir, { recursive: true });
  index[locale] = [];
  for (const service of manifest.services) {
    const { spec, missing } = mergeSpec(service, locale);
    if (locale === "pt-BR" && missing.length) {
      console.error(`${service}: strings with no Portuguese translation in openapi-i18n/pt-BR/_common.json:\n  ${missing.join("\n  ")}`);
      failed = true;
    }
    writeFileSync(join(dir, `${service}.json`), JSON.stringify(spec));
    index[locale].push({ slug: service, title: spec.info.title, url: `openapi/${locale}/${service}.json` });
  }
}
writeFileSync(join(SITE, "static/openapi/index.json"), JSON.stringify(index, null, 2));
if (failed) process.exit(1);
console.log(`merged ${manifest.services.length} contracts x ${locales.length} locales`);

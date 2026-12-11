import { readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { REPO, SITE, manifest, sha } from "./lib.mjs";

const stamps = {};
for (const [id, page] of Object.entries(manifest.pages)) {
  if (page.kind === "doc") stamps[id] = await sha(readFileSync(join(REPO, "docs", page.source), "utf8"));
}
writeFileSync(join(SITE, "translations/en/sources.json"), JSON.stringify(stamps, null, 2) + "\n");

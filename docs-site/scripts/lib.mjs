import { readFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

export const SITE = join(dirname(fileURLToPath(import.meta.url)), "..");
export const REPO = join(SITE, "..");
export const manifest = JSON.parse(readFileSync(join(SITE, "content/manifest.json"), "utf8"));
export const locales = manifest.locales;
export const readJson = (path) => JSON.parse(readFileSync(path, "utf8"));
export const sha = async (text) => (await import("node:crypto")).createHash("sha256").update(text).digest("hex");

export function stringsOf(locale) {
  return readJson(join(SITE, "openapi-i18n", locale, "_common.json")).strings;
}

import { readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { REPO } from "./util.mjs";

const dir = join(REPO, "tools/docs-visual/icones");
const cache = new Map();

export function iconNames() {
  return readdirSync(dir).filter((f) => f.endsWith(".svg")).map((f) => f.replace(/\.svg$/, "")).sort();
}

function symbolOf(name) {
  if (cache.has(name)) return cache.get(name);
  const raw = readFileSync(join(dir, `${name}.svg`), "utf8");
  const inner = /<svg[^>]*>([\s\S]*)<\/svg>/.exec(raw)[1].replace(/<title>[\s\S]*?<\/title>/, "").trim();
  const sym = `<symbol id="i-${name}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.75" stroke-linecap="round" stroke-linejoin="round">${inner}</symbol>`;
  cache.set(name, sym);
  return sym;
}

export const icon = (name, cls = "ic") => `<svg class="${cls}" width="24" height="24" aria-hidden="true" focusable="false"><use href="#i-${name}"/></svg>`;

export function spriteFor(html) {
  const used = [...new Set([...html.matchAll(/href="#i-([\w-]+)"/g)].map((m) => m[1]))].sort();
  if (!used.length) return "";
  return `<svg class="sprite" width="0" height="0" aria-hidden="true" focusable="false"><defs>${used.map(symbolOf).join("")}</defs></svg>`;
}

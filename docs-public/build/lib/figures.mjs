import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { REPO, esc } from "./util.mjs";

const PALETTE = {
  "#0e1317": "--d-ink",
  "#47525c": "--d-t2",
  "#5f6b76": "--d-t3",
  "#0a6e94": "--d-accent",
  "#b42318": "--d-fail",
  "#8a5100": "--d-warn",
  "#0b7a4b": "--d-ok",
  "#8b959d": "--d-dash",
  "#cdd1d4": "--d-line",
  "#f5f6f7": "--d-zone",
  "#ffffff": "--d-card",
};

export const figureCss = () => {
  const attr = Object.entries(PALETTE).flatMap(([hex, v]) => [
    `.fig [stroke="${hex}"]{stroke:var(${v})}`,
    `.fig [fill="${hex}"]{fill:var(${v})}`,
  ]);
  return attr.join("\n");
};

function scopeStyle(style) {
  const rules = [];
  for (const [, sel, body] of style.matchAll(/([^{}]+)\{([^}]*)\}/g)) {
    let b = body;
    for (const [hex, v] of Object.entries(PALETTE)) b = b.replaceAll(new RegExp(hex, "gi"), `var(${v})`);
    b = b.replace(/font-family:\s*'Geist Mono[^;]*;/g, "font-family: var(--mono);").replace(/font-family:\s*'Geist Variable'[^;]*;/g, "font-family: var(--sans);");
    const scoped = sel.split(",").map((s) => `.fig ${s.trim()}`).join(",");
    rules.push(`${scoped}{${b.trim()}}`);
  }
  return rules.join("\n");
}

let sharedStyle = null;

export function loadFigure(id, lang) {
  const file = join(REPO, "docs/diagramas", lang === "en" ? `${id}.svg` : `${id}.pt.svg`);
  if (!existsSync(file)) throw new Error(`figure ${id} (${lang}) has no SVG at ${file}`);
  let svg = readFileSync(file, "utf8");
  const style = /<style>([\s\S]*?)<\/style>/.exec(svg)?.[1] ?? "";
  if (!sharedStyle) sharedStyle = scopeStyle(style);
  const view = /viewBox="0 0 (\d+) (\d+)"/.exec(svg);
  let w = Number(view[1]);
  let h = Number(view[2]);
  let top = 0;
  const ys = [...svg.matchAll(/<text [^>]*y="(\d+)"[^>]*class="(?:title|subtitle|title-big|subtitle-big)[^"]*"/g)].map((m) => Number(m[1]));
  if (ys.length) top = Math.max(...ys) + 28;
  svg = svg.replace(/<text [^>]*class="(?:title|subtitle|title-big|subtitle-big)[^"]*"[^>]*>[\s\S]*?<\/text>\n?/g, "");
  const srcY = [...svg.matchAll(/<text [^>]*y="(\d+)"[^>]*class="src mono"/g)].map((m) => Number(m[1]));
  let bottom = h;
  if (srcY.length) bottom = Math.min(...srcY) - 24;
  svg = svg.replace(/<text [^>]*class="src mono"[^>]*>[\s\S]*?<\/text>\n?/g, "");
  svg = svg.replace(/<rect class="f-badge-\w+" x="\d+" y="\d+" width="6"[^>]*\/>\n?/g, "");
  const nh = bottom - top;
  const title = /<title id="[^"]*">([^<]*)<\/title>/.exec(svg)?.[1] ?? id;
  const desc = /<desc id="[^"]*">([^<]*)<\/desc>/.exec(svg)?.[1] ?? "";
  const ns = `f-${id}-`;
  svg = svg.replace(/<style>[\s\S]*?<\/style>\n?/, "");
  svg = svg.replace(/\sid="([^"]+)"/g, (m, i) => ` id="${ns}${i}"`);
  svg = svg.replace(/href="#([^"]+)"/g, (m, i) => `href="#${ns}${i}"`);
  svg = svg.replace(/url\(#([^)]+)\)/g, (m, i) => `url(#${ns}${i})`);
  svg = svg.replace(/aria-labelledby="[^"]*"/, `aria-labelledby="${ns}title-${id} ${ns}desc-${id}"`);
  svg = svg.replace(/<svg [^>]*>/, `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 ${top} ${w} ${nh}" role="img" aria-labelledby="${ns}title-${id} ${ns}desc-${id}" preserveAspectRatio="xMidYMid meet">`);
  svg = svg.replace(/\sdata-max="[^"]*"/g, "");
  svg = svg.replace(/<\?xml[^>]*\?>\n?/, "");
  return { svg, width: w, height: nh, title: esc(title), desc: esc(desc) };
}

export const sharedFigureStyle = () => {
  if (!sharedStyle) loadFigure("system-overview", "en");
  return sharedStyle;
};

const DARK = {
  "#0e1317": "#e9edf0",
  "#47525c": "#a4afb9",
  "#5f6b76": "#8793a0",
  "#0a6e94": "#5cc4ee",
  "#b42318": "#ff8f85",
  "#8a5100": "#f2a93b",
  "#0b7a4b": "#4ade9a",
  "#8b959d": "#5f6b76",
  "#cdd1d4": "#2c3740",
  "#f5f6f7": "#12181c",
  "#ffffff": "#182026",
};

export function standaloneSvg(id, lang, theme) {
  const file = join(REPO, "docs/diagramas", lang === "en" ? `${id}.svg` : `${id}.pt.svg`);
  let svg = readFileSync(file, "utf8").replace(/<\?xml[^>]*\?>\n?/, "");
  if (theme === "dark") for (const [a, b] of Object.entries(DARK)) svg = svg.replaceAll(new RegExp(a, "gi"), b);
  return svg;
}

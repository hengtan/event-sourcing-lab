import { color, esc, footer, header, iconUse, loadIcons, textEl, wrapSvg } from "./draw.mjs";

export function renderCatalog(d) {
  const icons = loadIcons();
  const names = Object.keys(icons);
  const cols = 8;
  const cw = 176;
  const ch = 136;
  const gap = 16;
  const x0 = 40;
  const y0 = 128;
  const rows = Math.ceil(names.length / cols);
  const parts = [...header(d)];
  names.forEach((name, i) => {
    const x = x0 + (i % cols) * (cw + gap);
    const y = y0 + Math.floor(i / cols) * (ch + gap);
    parts.push(`<rect class="box" x="${x}" y="${y}" width="${cw}" height="${ch}" rx="12"/>`);
    parts.push(iconUse(name, x + cw / 2 - 24, y + 20, 48));
    parts.push(`<text x="${x + cw / 2}" y="${y + 92}" class="node-title" text-anchor="middle" data-max="${cw - 16}">${esc(d.dict?.[icons[name].title] ?? icons[name].title)}</text>`);
    parts.push(`<text x="${x + cw / 2}" y="${y + 114}" class="node-code" text-anchor="middle" data-max="${cw - 16}">${esc(`i-${name}`)}</text>`);
  });
  const bottom = y0 + rows * (ch + gap);
  parts.push(...footer(bottom + 8, d.sources, d.lang));
  return wrapSvg(d, 1600, bottom + 56, parts, new Set(names), icons);
}

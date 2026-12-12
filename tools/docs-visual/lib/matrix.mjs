import { edgePath, esc, footer, iconUse, loadIcons, textEl, up8, wrapSvg, wrapText } from "./draw.mjs";

const MARGIN = 40;
const QW = 408;
const ARROW = 48;
const GAP = 12;

const items = (v) => (Array.isArray(v) ? v : v ? [v] : []);

function cellLines(cell, w) {
  const out = [];
  for (const it of items(cell)) {
    if (typeof it === "string") out.push({ kind: "item", text: it, h: 24 });
    else for (const l of wrapText(it.text, 15, 400, w)) out.push({ kind: it.tone === "warn" ? "note-warn" : "note", text: l, h: 21 });
  }
  return out;
}

export function renderMatrix(d) {
  const icons = loadIcons();
  const used = new Set();
  const width = d.width ?? 1400;
  const cellW = Math.floor((width - 2 * MARGIN - QW - ARROW - 2 * GAP) / 3);
  const cx0 = MARGIN + QW + ARROW;
  const parts = [textEl(MARGIN, 68, d.title, "title-big", undefined, ` data-max="${width - 2 * MARGIN}"`)];
  let y = 68;
  for (const l of wrapText(d.subtitle, 19, 400, width - 2 * MARGIN)) {
    y += 32;
    parts.push(textEl(MARGIN, y, l, "subtitle-big", undefined, ` data-max="${width - 2 * MARGIN}"`));
  }
  y += 48;
  const heads = d.columns.map((c) => c.label);
  parts.push(textEl(MARGIN + 16, y, heads[0], "m-head", undefined, ` data-max="${QW - 16}"`));
  for (let c = 0; c < 3; c++) parts.push(textEl(cx0 + c * (cellW + GAP) + 12, y, heads[c + 1], "m-head", undefined, ` data-max="${cellW - 12}"`));
  y += 16;

  const edges = [];
  for (const row of d.rows) {
    const qLines = wrapText(row.question, 21, 600, QW - (row.icon ? 80 : 32));
    const cells = [row.doc, row.see, row.run].map((c) => cellLines(c, cellW - 24));
    const cellH = (ls) => 24 + ls.reduce((a, l) => a + l.h, 0) + 8;
    const h = up8(Math.max(88, 20 + qLines.length * 28 + 16, ...cells.map(cellH)));
    parts.push(`<rect class="box" x="${MARGIN}" y="${y}" width="${QW}" height="${h}" rx="12"/>`);
    if (row.icon) {
      used.add(row.icon);
      parts.push(iconUse(row.icon, MARGIN + 16, y + h / 2 - 16, 32));
    }
    const qx = MARGIN + (row.icon ? 64 : 16);
    let qy = y + (h - qLines.length * 28) / 2 + 21;
    for (const l of qLines) {
      parts.push(`<text x="${qx}" y="${qy}" class="m-question" data-max="${QW - (row.icon ? 80 : 32)}">${esc(l)}</text>`);
      qy += 28;
    }
    edges.push(edgePath([[MARGIN + QW + 6, y + h / 2], [cx0 - 6, y + h / 2]], "main"));
    cells.forEach((ls, c) => {
      const x = cx0 + c * (cellW + GAP);
      parts.push(`<rect class="${ls.length ? "box" : "box-planned"}" x="${x}" y="${y}" width="${cellW}" height="${h}" rx="12"/>`);
      let ty = y + (h - ls.reduce((a, l) => a + l.h, 0)) / 2;
      for (const l of ls) {
        ty += l.h;
        const base = l.kind === "item" ? ty - 6 : ty - 5;
        parts.push(`<text x="${x + 12}" y="${base}" class="m-${l.kind}" data-max="${cellW - 24}">${esc(l.text)}</text>`);
      }
    });
    y += h + 12;
  }

  const src = footer(y + 24, d.sources, d.lang, width - 2 * MARGIN);
  const height = y + 24 + 16 * Math.max(src.length, 1) + 24;
  return wrapSvg(d, width, height, [...edges, ...parts, ...src], used, icons);
}

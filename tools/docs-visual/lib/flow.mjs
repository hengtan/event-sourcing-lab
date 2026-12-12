import { edgePath, esc, footer, iconUse, loadIcons, textEl, up8, wrapSvg, wrapText } from "./draw.mjs";

const MARGIN = 40;
const GAP = 72;

const lines = (v) => (Array.isArray(v) ? v : v ? [v] : []);

function layoutCard(step, innerW) {
  const title = wrapText(step.title, 25, 600, innerW);
  const detail = lines(step.detail).flatMap((p) => wrapText(p, 19, 400, innerW));
  return { title, detail };
}

export function renderFlow(d) {
  const icons = loadIcons();
  const used = new Set();
  const width = d.width ?? 1400;
  const cols = d.columns ?? 3;
  const cw = Math.floor((width - 2 * MARGIN - (cols - 1) * GAP) / cols);
  const innerW = cw - 48;
  const parts = [textEl(MARGIN, 68, d.title, "title-big", undefined, ` data-max="${width - 2 * MARGIN}"`)];
  let y = 68;
  for (const l of wrapText(d.subtitle, 19, 400, width - 2 * MARGIN)) {
    y += 32;
    parts.push(textEl(MARGIN, y, l, "subtitle-big", undefined, ` data-max="${width - 2 * MARGIN}"`));
  }

  const cards = d.steps.map((s) => ({ s, ...layoutCard(s, innerW) }));
  const ch = up8(24 + 48 + 22 + Math.max(...cards.map((c) => c.title.length)) * 31 + 10 + Math.max(...cards.map((c) => c.detail.length)) * 27 + 24);
  const rows = Math.ceil(cards.length / cols);
  const top = y + 40;
  const pos = cards.map((_, i) => {
    const r = Math.floor(i / cols);
    const c = i % cols;
    const col = r % 2 === 0 ? c : cols - 1 - c;
    return { x: MARGIN + col * (cw + GAP), y: top + r * (ch + GAP), r, col };
  });

  const edges = [];
  cards.forEach(({ s, title, detail }, i) => {
    const { x, y: cy } = pos[i];
    const tone = s.tone ?? "accent";
    parts.push(`<rect class="card-${tone === "accent" ? "accent" : tone}" x="${x}" y="${cy}" width="${cw}" height="${ch}" rx="16"/>`);
    parts.push(`<circle class="f-badge-${tone}" cx="${x + 24 + 20}" cy="${cy + 24 + 24}" r="20"/>`);
    parts.push(textEl(x + 44, cy + 24 + 24 + 8, i + 1, "f-num"));
    if (s.icon) {
      used.add(s.icon);
      parts.push(iconUse(s.icon, x + 24 + 40 + 20, cy + 24, 48));
    }
    if (s.tag) parts.push(`<text x="${x + cw - 24}" y="${cy + 24 + 24 + 5}" class="f-tag f-tag-${tone}" text-anchor="end" data-max="${cw - 156}">${esc(s.tag)}</text>`);
    let ty = cy + 24 + 48 + 22 + 22;
    for (const l of title) {
      parts.push(`<text x="${x + 24}" y="${ty}" class="f-title" data-max="${innerW}">${esc(l)}</text>`);
      ty += 31;
    }
    ty += 10 - 4;
    for (const l of detail) {
      parts.push(`<text x="${x + 24}" y="${ty}" class="f-detail" data-max="${innerW}">${esc(l)}</text>`);
      ty += 27;
    }
    if (i > 0) {
      const a = pos[i - 1];
      const b = pos[i];
      const kind = s.arrow ?? "main";
      if (a.r === b.r) {
        const dir = b.x > a.x ? 1 : -1;
        const ay = a.y + ch / 2;
        const from = dir > 0 ? a.x + cw + 6 : a.x - 6;
        const to = dir > 0 ? b.x - 6 : b.x + cw + 6;
        edges.push(edgePath([[from, ay], [to, ay]], kind));
      } else {
        const ax = a.x + cw / 2;
        edges.push(edgePath([[ax, a.y + ch + 6], [ax, b.y - 6]], kind));
      }
    }
  });

  let bottom = top + rows * ch + (rows - 1) * GAP;
  if (d.callout) {
    const c = d.callout;
    const tone = c.tone ?? "accent";
    const cwid = width - 2 * MARGIN;
    const body = lines(c.lines).flatMap((p) => wrapText(p, 19, 400, cwid - 64));
    const h = up8(24 + 30 + body.length * 28 + 20);
    const cy = bottom + 48;
    parts.push(`<rect class="note" x="${MARGIN}" y="${cy}" width="${cwid}" height="${h}" rx="16"/>`);
    parts.push(`<rect class="f-badge-${tone}" x="${MARGIN}" y="${cy + 12}" width="6" height="${h - 24}" rx="3"/>`);
    parts.push(`<text x="${MARGIN + 32}" y="${cy + 40}" class="f-call-title" data-max="${cwid - 64}">${esc(c.title)}</text>`);
    body.forEach((l, i) => parts.push(`<text x="${MARGIN + 32}" y="${cy + 72 + i * 28}" class="f-call" data-max="${cwid - 64}">${esc(l)}</text>`));
    bottom = cy + h;
  }

  const src = footer(bottom + 40, d.sources, d.lang, width - 2 * MARGIN);
  const height = bottom + 40 + 16 * Math.max(src.length, 1) + 24;
  return wrapSvg(d, width, height, [...edges, ...parts, ...src], used, icons);
}

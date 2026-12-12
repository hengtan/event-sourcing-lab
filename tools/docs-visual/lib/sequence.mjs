import { color, edgePath, esc, footer, header, legendBlock, loadIcons, nodeBox, textEl, textWidth, up8, wrapSvg } from "./draw.mjs";

const LINE = 17;

export function renderSequence(d) {
  const icons = loadIcons();
  const used = new Set();
  const width = d.width ?? 1600;
  const pw = d.participantWidth ?? 192;
  const parts = d.participants;
  const x = {};
  parts.forEach((p, i) => {
    x[p.id] = p.x ?? Math.round(40 + pw / 2 + (i * (width - 80 - pw)) / Math.max(parts.length - 1, 1));
  });

  const under = [];
  const lines = [];
  const over = [];
  const top = 128;
  const boxes = [];
  let boxH = 72;
  for (const p of parts) {
    if (p.icon) used.add(p.icon);
    const { svg, h } = nodeBox({ id: p.id, x: x[p.id] - pw / 2, y: top, w: pw, icon: p.icon, title: p.title, detail: p.detail, tag: p.tag, planned: p.planned });
    boxes.push(...svg);
    boxH = Math.max(boxH, h);
  }

  let y = top + boxH + 36;
  let n = 0;
  const kindsUsed = new Set();

  const labelLines = (s) => (s.label ? (Array.isArray(s.label) ? s.label : [s.label]) : []);

  function message(s) {
    kindsUsed.add(s.kind);
    const ll = labelLines(s);
    const nl = ll.length + (s.code ? 1 : 0);
    const failCls = s.kind === "fail" ? " label-fail" : "";
    const num = s.number === false ? null : ++n;
    const x1 = x[s.from];
    const x2 = x[s.to];
    const ay = y + 8 + LINE * nl + 8;
    const dir = x2 >= x1 ? 1 : -1;
    let cx;
    if (s.from === s.to) {
      const loop = [[x1, ay], [x1 + 44, ay], [x1 + 44, ay + 26], [x1, ay + 26]];
      over.push(edgePath(loop, s.kind));
      cx = x1 + 52;
      let ty = ay - 4;
      ll.forEach((l) => { over.push(textEl(cx, ty, l, `label halo${failCls}`)); ty += LINE; });
      if (s.code) over.push(textEl(cx, ty, s.code, "label-code halo"));
      if (num) {
        over.push(`<circle class="${s.kind === "fail" ? "num-fail" : "num"}" cx="${x1 + 14}" cy="${ay}" r="10"/>`);
        over.push(textEl(x1 + 14, ay + 4, num, "num-text"));
      }
      y = ay + 26 + 20;
      return;
    }
    over.push(edgePath([[x1, ay], [x2, ay]], s.kind));
    cx = (x1 + x2) / 2 + (num ? dir * 8 : 0);
    let ty = y + 8 + 12;
    for (const l of ll) {
      over.push(`<text x="${cx}" y="${ty}" class="label elabel halo${failCls}" text-anchor="middle" data-max="${Math.abs(x2 - x1) - 56}">${esc(l)}</text>`);
      ty += LINE;
    }
    if (s.code) over.push(`<text x="${cx}" y="${ty}" class="label-code elabel halo" text-anchor="middle" data-max="${Math.abs(x2 - x1) - 56}">${esc(s.code)}</text>`);
    if (num) {
      over.push(`<circle class="${s.kind === "fail" ? "num-fail" : "num"}" cx="${x1 + dir * 14}" cy="${ay}" r="10"/>`);
      over.push(textEl(x1 + dir * 14, ay + 4, num, "num-text"));
    }
    y = ay + 20;
  }

  function note(s) {
    const ids = Array.isArray(s.over) ? s.over : [s.over];
    const xs = ids.map((i) => x[i]);
    const minX = Math.min(...xs);
    const maxX = Math.max(...xs);
    const w = s.w ?? Math.max(maxX - minX + pw - 24, 232);
    const nx = Math.round((minX + maxX) / 2 - w / 2);
    const h = up8(16 + s.lines.length * LINE + 12);
    over.push(`<rect class="note" x="${nx}" y="${y}" width="${w}" height="${h}" rx="10"/>`);
    s.lines.forEach((l, i) => over.push(`<text x="${nx + 14}" y="${y + 22 + i * LINE}" class="text${s.kind === "fail" ? " label-fail" : ""}" data-max="${w - 28}">${esc(l)}</text>`));
    y += h + 20;
  }

  function divider(s) {
    over.push(`<rect class="band" x="40" y="${y}" width="${width - 80}" height="28" rx="8"/>`);
    over.push(`<text x="56" y="${y + 19}" class="zone-label">${esc(s.divider.toUpperCase())}</text>`);
    y += 28 + 24;
  }

  let depth = 0;

  function group(g) {
    const ids = g.span ?? parts.map((p) => p.id);
    const xs = ids.map((i) => x[i]);
    const x0 = Math.min(...xs) - 64 + depth * 12;
    const x1 = Math.max(...xs) + 64 - depth * 12;
    depth++;
    const y0 = y;
    const tagW = textWidth(g.type, 12, 600) + 20;
    y += 34;
    g.branches.forEach((b, i) => {
      if (i > 0) {
        y += 4;
        over.push(`<line x1="${x0}" y1="${y}" x2="${x1}" y2="${y}" stroke="${color.dash}" stroke-width="1" stroke-dasharray="6 5"/>`);
        over.push(`<text x="${x0 + 14}" y="${y + 20}" class="text halo" data-max="${x1 - x0 - 28}">${esc(`[${b.label}]`)}</text>`);
        y += 32;
      }
      run(b.steps);
    });
    depth--;
    y += 4;
    under.push(`<rect class="frame" x="${x0}" y="${y0}" width="${x1 - x0}" height="${y - y0}" rx="10"/>`);
    over.push(`<rect class="frame-tag" x="${x0}" y="${y0}" width="${tagW}" height="22" rx="6"/>`);
    over.push(`<text x="${x0 + tagW / 2}" y="${y0 + 15}" class="text" text-anchor="middle" font-weight="600">${esc(g.type)}</text>`);
    over.push(`<text x="${x0 + tagW + 10}" y="${y0 + 15}" class="text" data-max="${x1 - x0 - tagW - 24}">${esc(`[${g.branches[0].label}]`)}</text>`);
    y += 24;
  }

  function run(steps) {
    for (const s of steps) {
      if (s.group) group(s.group);
      else if (s.note) note(s.note);
      else if (s.divider) divider(s);
      else if (s.gap) y += s.gap;
      else message(s);
    }
  }

  run(d.steps);

  const end = y;
  for (const p of parts) lines.push(`<line class="lifeline" x1="${x[p.id]}" y1="${top + boxH}" x2="${x[p.id]}" y2="${end}"/>`);

  const legendAt = d.legendAt ?? [40, end + 24];
  const legend = legendBlock(legendAt[0], legendAt[1], kindsUsed, d.legend ?? {}, [], d.lang);
  const srcY = legendAt[1] + legend.h + 32;
  const src = footer(srcY, d.sources, d.lang);
  const height = srcY + 16 * Math.max(src.length, 1) + 24;
  const all = [...header(d), ...under, ...lines, ...boxes, ...over, ...legend.svg, ...src];
  return wrapSvg(d, width, height, all, used, icons);
}

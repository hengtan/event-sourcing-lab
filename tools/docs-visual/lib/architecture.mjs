import { color, edgePath, esc, footer, header, legendBlock, loadIcons, nodeBox, textEl, textWidth, ui, up8, wrapSvg } from "./draw.mjs";

const anchor = (g, side, at = 0.5) => {
  if (side === "top") return [g.x + g.w * at, g.y];
  if (side === "bottom") return [g.x + g.w * at, g.y + g.h];
  if (side === "left") return [g.x, g.y + g.h * at];
  return [g.x + g.w, g.y + g.h * at];
};

const pickSides = (a, b) => {
  if (a.y + a.h <= b.y) return ["bottom", "top"];
  if (b.y + b.h <= a.y) return ["top", "bottom"];
  if (a.x + a.w <= b.x) return ["right", "left"];
  return ["left", "right"];
};

function route(e, geo) {
  const a = geo[e.from];
  const b = geo[e.to];
  if (!a || !b) throw new Error(`edge ${e.from} -> ${e.to}: unknown id`);
  const auto = pickSides(a, b);
  const fs = e.fromSide ?? auto[0];
  const ts = e.toSide ?? auto[1];
  const p1 = anchor(a, fs, e.fromAt);
  const p2 = anchor(b, ts, e.toAt);
  if (e.via) return [p1, ...e.via, p2];
  const vertical = fs === "bottom" || fs === "top";
  if (vertical && ts !== "top" && ts !== "bottom") return [p1, [p1[0], p2[1]], p2];
  if (!vertical && ts !== "left" && ts !== "right") return [p1, [p2[0], p1[1]], p2];
  if (vertical) {
    if (p1[0] === p2[0]) return [p1, p2];
    const my = e.mid ?? (p1[1] + p2[1]) / 2;
    return [p1, [p1[0], my], [p2[0], my], p2];
  }
  if (p1[1] === p2[1]) return [p1, p2];
  const mx = e.mid ?? (p1[0] + p2[0]) / 2;
  return [p1, [mx, p1[1]], [mx, p2[1]], p2];
}

function labelPos(points, zones, e) {
  if (e.labelAt) return { x: e.labelAt[0], y: e.labelAt[1], anchor: e.labelAt[2] ?? "middle" };
  let best = null;
  for (let i = 0; i < points.length - 1; i++) {
    const len = Math.abs(points[i + 1][0] - points[i][0]) + Math.abs(points[i + 1][1] - points[i][1]);
    if (!best || len > best.len) best = { len, i };
  }
  const [p, q] = [points[best.i], points[best.i + 1]];
  if (p[1] === q[1]) return { x: (p[0] + q[0]) / 2, y: p[1] - 8, anchor: "middle" };
  return { x: p[0] + 10, y: (p[1] + q[1]) / 2 + 4, anchor: "start" };
}

export function renderArchitecture(d) {
  const icons = loadIcons();
  const used = new Set();
  const body = [...header(d)];
  const geo = {};
  const under = [];
  const over = [];
  let maxY = 0;

  for (const z of d.zones ?? []) {
    geo[z.id] = { x: z.x, y: z.y, w: z.w, h: z.h };
    under.push(`<rect class="${z.inner ? "zone-inner" : "zone"}" x="${z.x}" y="${z.y}" width="${z.w}" height="${z.h}" rx="16"/>`);
    under.push(textEl(z.labelAnchor === "end" ? z.x + z.w - 24 : z.x + 24 + (z.labelDx ?? 0), z.y + 28, z.label, "zone-label", z.labelAnchor));
    maxY = Math.max(maxY, z.y + z.h);
  }

  for (const n of d.nodes ?? []) {
    n.w = n.w ?? 200;
    if (n.icon) used.add(n.icon);
    const { svg, h } = nodeBox(n);
    geo[n.id] = { x: n.x, y: n.y, w: n.w, h };
    over.push(...svg);
    maxY = Math.max(maxY, n.y + h);
  }

  for (const note of d.notes ?? []) {
    const lines = note.lines ?? [];
    const h = note.h ?? up8(20 + 22 + lines.length * 18 + 12);
    geo[note.id ?? `note-${note.x}-${note.y}`] = { x: note.x, y: note.y, w: note.w, h };
    over.push(`<rect class="note" x="${note.x}" y="${note.y}" width="${note.w}" height="${h}" rx="12"/>`);
    over.push(`<text x="${note.x + 20}" y="${note.y + 28}" class="node-title" data-max="${note.w - 40}">${esc(note.title)}</text>`);
    lines.forEach((l, i) => over.push(`<text x="${note.x + 20}" y="${note.y + 52 + i * 18}" class="text" data-max="${note.w - 40}">${esc(l)}</text>`));
    maxY = Math.max(maxY, note.y + h);
  }

  const kindsUsed = new Set();
  const labels = [];
  for (const e of d.edges ?? []) {
    kindsUsed.add(e.kind);
    const pts = route(e, geo);
    over.push(edgePath(pts, e.kind));
    if (e.label) {
      const lp = labelPos(pts, d.zones ?? [], e);
      const inZone = (d.zones ?? []).some((z) => lp.x > z.x && lp.x < z.x + z.w && lp.y > z.y && lp.y < z.y + z.h);
      const cls = `label elabel ${inZone ? "halo-zone" : "halo"}${e.kind === "fail" ? " label-fail" : ""}`;
      labels.push(textEl(lp.x, lp.y, e.label, cls, lp.anchor));
    }
  }

  const planned = (d.nodes ?? []).some((n) => n.planned);
  const extras = planned ? [{ cls: "box-planned", text: ui[d.lang ?? "en"].planned }] : [];
  const legendAt = d.legendAt ?? [40, maxY + 32];
  const legend = legendBlock(legendAt[0], legendAt[1], kindsUsed, d.legend ?? {}, extras, d.lang);
  const bottom = Math.max(legendAt[1] + legend.h, maxY);
  const srcY = bottom + 32;
  const src = footer(srcY, d.sources, d.lang);
  const height = srcY + 16 * Math.max(src.length, 1) + 24;
  const width = d.width ?? 1600;

  const parts = [...under, ...over, ...labels, ...legend.svg, ...src];
  parts.splice(0, 0, ...body);
  return wrapSvg(d, width, d.height ?? height, parts, used, icons);
}

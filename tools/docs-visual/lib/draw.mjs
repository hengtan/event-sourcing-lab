import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

export const here = path.dirname(fileURLToPath(import.meta.url));
export const toolDir = path.resolve(here, "..");

export const color = {
  bg: "#ffffff", zone: "#f5f6f7", line: "#cdd1d4", dash: "#8b959d", ink: "#0e1317", text2: "#47525c", text3: "#5f6b76",
  accent: "#0a6e94", fail: "#b42318", ok: "#0b7a4b", warn: "#8a5100",
};

export const kinds = {
  main: { stroke: color.accent, dash: "", marker: "accent" },
  response: { stroke: color.accent, dash: "7 5", marker: "accent" },
  call: { stroke: color.text3, dash: "", marker: "grey" },
  async: { stroke: color.text3, dash: "1 5", marker: "grey" },
  fail: { stroke: color.fail, dash: "", marker: "fail" },
};

export const ui = {
  en: {
    locale: "en",
    legend: "LEGEND",
    derived: "Derived from:",
    planned: "planned, not deployed yet",
    kinds: {
      main: "request or main path, in order",
      response: "response",
      call: "call to another component",
      async: "asynchronous, event or background work",
      fail: "failure or compensation",
    },
  },
  pt: {
    locale: "pt-BR",
    legend: "LEGENDA",
    derived: "Derivado de:",
    planned: "planejado, ainda não implantado",
    kinds: {
      main: "requisição ou caminho principal, em ordem",
      response: "resposta",
      call: "chamada a outro componente",
      async: "assíncrono, evento ou trabalho em segundo plano",
      fail: "falha ou compensação",
    },
  },
};

export const esc = (s) => String(s).replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");

const narrow = new Set("iljtfI.,:;'|!()[]/ ");
const wide = new Set("mwMW@");
export function textWidth(text, size, weight = 400, mono = false) {
  if (mono) return text.length * size * 0.6;
  let w = 0;
  for (const ch of text) {
    if (narrow.has(ch)) w += 0.3;
    else if (wide.has(ch)) w += 0.88;
    else if (ch >= "A" && ch <= "Z") w += 0.66;
    else if (ch >= "0" && ch <= "9") w += 0.6;
    else w += 0.56;
  }
  return w * size * (weight >= 600 ? 1.05 : 1);
}

export const up8 = (n) => Math.ceil(n / 8) * 8;

export function loadIcons() {
  const dir = path.join(toolDir, "icones");
  const icons = {};
  for (const file of fs.readdirSync(dir).filter((f) => f.endsWith(".svg")).sort()) {
    const raw = fs.readFileSync(path.join(dir, file), "utf8");
    const title = /<title>(.*?)<\/title>/.exec(raw)[1];
    const body = raw.split("\n").filter((l) => l.startsWith("  <") && !l.startsWith("  <title")).join("\n");
    icons[file.replace(/\.svg$/, "")] = { title, body };
  }
  return icons;
}

export function iconDefs(used, icons) {
  const symbols = [...used].sort().map((name) => {
    if (!icons[name]) throw new Error(`unknown icon "${name}"`);
    return `    <symbol id="i-${name}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.75" stroke-linecap="round" stroke-linejoin="round">\n${icons[name].body.replace(/^ {2}/gm, "      ")}\n    </symbol>`;
  });
  return `<defs id="icons">\n${symbols.join("\n")}\n  </defs>`;
}

export const css = `
    text { font-family: 'Geist Variable', 'Geist', -apple-system, 'Helvetica Neue', 'Liberation Sans', Arial, sans-serif; fill: ${color.ink}; }
    .title { font-size: 28px; font-weight: 600; letter-spacing: -0.02em; }
    .subtitle { font-size: 15px; fill: ${color.text2}; }
    .zone { fill: ${color.zone}; }
    .zone-inner { fill: ${color.zone}; stroke: ${color.dash}; stroke-width: 1.5; stroke-dasharray: 8 6; }
    .zone-label { font-size: 12px; font-weight: 600; letter-spacing: .08em; fill: ${color.text2}; }
    .box { fill: ${color.bg}; stroke: ${color.line}; stroke-width: 1; }
    .box-planned { fill: ${color.bg}; stroke: ${color.warn}; stroke-width: 1; stroke-dasharray: 5 4; }
    .note { fill: ${color.bg}; stroke: ${color.dash}; stroke-width: 1; stroke-dasharray: 4 4; }
    .frame { fill: none; stroke: ${color.dash}; stroke-width: 1; }
    .frame-tag { fill: ${color.zone}; stroke: ${color.dash}; stroke-width: 1; }
    .band { fill: ${color.zone}; }
    .node-title { font-size: 15px; font-weight: 600; }
    .node-detail { font-size: 13px; fill: ${color.text2}; }
    .node-code { font-family: 'Geist Mono Variable', 'Geist Mono', ui-monospace, 'SF Mono', Menlo, 'DejaVu Sans Mono', monospace; font-size: 11.5px; fill: ${color.accent}; }
    .tag { font-size: 10.5px; font-weight: 600; letter-spacing: .06em; fill: ${color.warn}; }
    .text { font-size: 12.5px; fill: ${color.text2}; }
    .label { font-size: 12.5px; fill: ${color.ink}; }
    .label-code { font-family: 'Geist Mono Variable', 'Geist Mono', ui-monospace, 'SF Mono', Menlo, 'DejaVu Sans Mono', monospace; font-size: 11.5px; fill: ${color.accent}; }
    .label-fail { fill: ${color.fail}; }
    .halo { paint-order: stroke; stroke: ${color.bg}; stroke-width: 5px; stroke-linejoin: round; }
    .halo-zone { paint-order: stroke; stroke: ${color.zone}; stroke-width: 5px; stroke-linejoin: round; }
    .edge { fill: none; stroke-width: 1.75; stroke-linecap: round; stroke-linejoin: round; }
    .lifeline { stroke: ${color.dash}; stroke-width: 1; stroke-dasharray: 3 5; }
    .num { fill: ${color.accent}; }
    .num-fail { fill: ${color.fail}; }
    .num-text { font-size: 11.5px; font-weight: 700; fill: #ffffff; text-anchor: middle; }
    .icon { color: ${color.ink}; }
    .mono { font-family: 'Geist Mono Variable', 'Geist Mono', ui-monospace, 'SF Mono', Menlo, 'DejaVu Sans Mono', monospace; }
    .title-big { font-size: 40px; font-weight: 600; letter-spacing: -0.02em; }
    .subtitle-big { font-size: 19px; fill: ${color.text2}; }
    .card { fill: ${color.bg}; stroke: ${color.line}; stroke-width: 1.5; }
    .card-accent { fill: ${color.bg}; stroke: ${color.accent}; stroke-width: 2.5; }
    .card-ok { fill: ${color.bg}; stroke: ${color.ok}; stroke-width: 2.5; }
    .card-fail { fill: ${color.bg}; stroke: ${color.fail}; stroke-width: 2.5; }
    .card-warn { fill: ${color.bg}; stroke: ${color.warn}; stroke-width: 2.5; stroke-dasharray: 8 6; }
    .f-title { font-size: 25px; font-weight: 600; letter-spacing: -0.01em; }
    .f-detail { font-size: 19px; fill: ${color.text2}; }
    .f-tag { font-size: 13px; font-weight: 700; letter-spacing: .08em; }
    .f-tag-accent { fill: ${color.accent}; }
    .f-tag-ok { fill: ${color.ok}; }
    .f-tag-fail { fill: ${color.fail}; }
    .f-tag-warn { fill: ${color.warn}; }
    .f-num { font-size: 22px; font-weight: 700; fill: #ffffff; text-anchor: middle; }
    .f-badge-accent { fill: ${color.accent}; }
    .f-badge-ok { fill: ${color.ok}; }
    .f-badge-fail { fill: ${color.fail}; }
    .f-badge-warn { fill: ${color.warn}; }
    .f-call-title { font-size: 22px; font-weight: 600; }
    .f-call { font-size: 19px; fill: ${color.text2}; }
    .m-head { font-size: 14px; font-weight: 700; letter-spacing: .08em; fill: ${color.text2}; }
    .m-question { font-size: 21px; font-weight: 600; letter-spacing: -0.01em; }
    .m-item { font-family: 'Geist Mono Variable', 'Geist Mono', ui-monospace, 'SF Mono', Menlo, 'DejaVu Sans Mono', monospace; font-size: 16px; fill: ${color.accent}; }
    .m-note { font-size: 15px; fill: ${color.text2}; }
    .m-note-warn { font-size: 15px; fill: ${color.warn}; }
    .src { font-size: 11px; fill: ${color.text3}; }`;

export function markers() {
  const m = (id, c) => `    <marker id="m-${id}" viewBox="0 0 10 10" refX="8.5" refY="5" markerWidth="10" markerHeight="10" markerUnits="userSpaceOnUse" orient="auto-start-reverse"><path d="M2.5 1.5L8.5 5l-6 3.5" fill="none" stroke="${c}" stroke-width="1.75" stroke-linecap="round" stroke-linejoin="round"/></marker>`;
  return `<defs id="markers">\n${m("accent", color.accent)}\n${m("grey", color.text3)}\n${m("fail", color.fail)}\n  </defs>`;
}

export function roundedPath(points, r = 8) {
  const pts = points.filter((p, i) => i === 0 || p[0] !== points[i - 1][0] || p[1] !== points[i - 1][1]);
  if (pts.length < 2) return "";
  let d = `M${pts[0][0]} ${pts[0][1]}`;
  for (let i = 1; i < pts.length - 1; i++) {
    const [px, py] = pts[i - 1];
    const [cx, cy] = pts[i];
    const [nx, ny] = pts[i + 1];
    const l1 = Math.hypot(cx - px, cy - py);
    const l2 = Math.hypot(nx - cx, ny - cy);
    const rr = Math.min(r, l1 / 2, l2 / 2);
    const ax = cx - ((cx - px) / l1) * rr;
    const ay = cy - ((cy - py) / l1) * rr;
    const bx = cx + ((nx - cx) / l2) * rr;
    const by = cy + ((ny - cy) / l2) * rr;
    d += `L${ax} ${ay}Q${cx} ${cy} ${bx} ${by}`;
  }
  const last = pts[pts.length - 1];
  return d + `L${last[0]} ${last[1]}`;
}

export function edgePath(points, kind) {
  const k = kinds[kind];
  if (!k) throw new Error(`unknown edge kind "${kind}"`);
  const dash = k.dash ? ` stroke-dasharray="${k.dash}"` : "";
  return `<path class="edge" stroke="${k.stroke}"${dash} d="${roundedPath(points)}" marker-end="url(#m-${k.marker})"/>`;
}

export function textEl(x, y, str, cls, anchor, extra = "") {
  const a = anchor && anchor !== "start" ? ` text-anchor="${anchor}"` : "";
  return `<text x="${x}" y="${y}" class="${cls}"${a}${extra}>${esc(str)}</text>`;
}

export function header(d) {
  const out = [textEl(40, 64, d.title, "title", undefined, ` data-max="${(d.width ?? 1600) - 80}"`), textEl(40, 92, d.subtitle, "subtitle", undefined, ` data-max="${(d.width ?? 1600) - 80}"`)];
  return out;
}

export function legendBlock(x, y, usedKinds, overrides = {}, extras = [], lang = "en") {
  const items = [...usedKinds].map((k) => ({ kind: k, text: overrides[k] ?? ui[lang].kinds[k] }));
  const rows = items.length + extras.length;
  if (rows === 0) return { svg: [], w: 0, h: 0 };
  const w = Math.max(360, Math.ceil(88 + Math.max(0, ...items.concat(extras).map((it) => textWidth(it.text, 12.5))) + 24));
  const h = 56 + rows * 28;
  const out = [`<rect class="box" x="${x}" y="${y}" width="${w}" height="${h}" rx="12"/>`, textEl(x + 24, y + 32, ui[lang].legend, "zone-label")];
  items.forEach((it, i) => {
    const cy = y + 62 + i * 28;
    const k = kinds[it.kind];
    out.push(edgePath([[x + 24, cy], [x + 72, cy]], it.kind));
    out.push(textEl(x + 88, cy + 4, it.text, "text", undefined, ` data-max="${w - 88 - 16}"`));
  });
  extras.forEach((ex, i) => {
    const cy = y + 62 + (items.length + i) * 28;
    out.push(`<rect class="${ex.cls}" x="${x + 24}" y="${cy - 8}" width="48" height="16" rx="5"/>`);
    out.push(textEl(x + 88, cy + 4, ex.text, "text", undefined, ` data-max="${w - 88 - 16}"`));
  });
  return { svg: out, w, h };
}

export function footer(y, sources, lang = "en", maxW = 1480) {
  if (!sources?.length) return [];
  const text = `${ui[lang].derived} ${sources.join(", ")}`;
  const out = [];
  let line = "";
  let ly = y;
  for (const part of text.split(" ")) {
    if (textWidth(`${line} ${part}`, 11, 400, true) > maxW) {
      out.push(textEl(40, ly, line, "src mono"));
      line = part;
      ly += 16;
    } else line = line ? `${line} ${part}` : part;
  }
  out.push(textEl(40, ly, line, "src mono"));
  return out;
}

export function wrapSvg(d, width, height, bodyParts, usedIcons, icons) {
  const ids = `id="t-${d.id}" `;
  return `<?xml version="1.0" encoding="UTF-8"?>
<svg xmlns="http://www.w3.org/2000/svg" xml:lang="${ui[d.lang ?? "en"].locale}" width="${width}" height="${height}" viewBox="0 0 ${width} ${height}" role="img" aria-labelledby="title-${d.id} desc-${d.id}">
  <title id="title-${d.id}">${esc(d.title)}</title>
  <desc id="desc-${d.id}">${esc(d.description)}</desc>
  <style>${css}
  </style>
  ${markers()}
  ${iconDefs(usedIcons, icons)}
  <rect width="${width}" height="${height}" fill="${color.bg}"/>
${bodyParts.map((p) => "  " + p).join("\n")}
</svg>
`;
}

export function iconUse(name, x, y, size = 32) {
  return `<use href="#i-${name}" x="${x}" y="${y}" width="${size}" height="${size}" class="icon"/>`;
}

export function nodeBox(n, cls = "box") {
  const detail = Array.isArray(n.detail) ? n.detail : n.detail ? [n.detail] : [];
  const extra = (n.code ? 1 : 0) + detail.length;
  const stack = Boolean(n.stack && n.icon);
  const h = n.h ?? (stack ? up8(14 + 32 + 8 + 22 + 19 * extra + 14) : Math.max(72, up8(14 + 22 + 19 * extra + 14)));
  const w = n.w;
  const hasIcon = Boolean(n.icon);
  const tx = n.x + (hasIcon && !stack ? 64 : stack ? 16 : 20);
  const avail = w - (tx - n.x) - 12;
  const out = [`<rect class="${n.planned ? "box-planned" : cls}" data-id="${esc(n.id)}" x="${n.x}" y="${n.y}" width="${w}" height="${h}" rx="12"/>`];
  let ty;
  if (stack) {
    out.push(iconUse(n.icon, n.x + 16, n.y + 14));
    ty = n.y + 14 + 32 + 8 + 16;
  } else {
    if (hasIcon) out.push(iconUse(n.icon, n.x + 16, n.y + h / 2 - 16));
    ty = n.y + (h - (22 + 19 * extra)) / 2 + 16;
  }
  out.push(`<text x="${tx}" y="${ty}" class="node-title" data-max="${avail}">${esc(n.title)}</text>`);
  ty += 20;
  if (n.code) {
    out.push(`<text x="${tx}" y="${ty}" class="node-code" data-max="${avail}">${esc(n.code)}</text>`);
    ty += 19;
  }
  for (const l of detail) {
    out.push(`<text x="${tx}" y="${ty}" class="node-detail" data-max="${avail}">${esc(l)}</text>`);
    ty += 19;
  }
  if (n.tag) out.push(`<text x="${n.x + w - 12}" y="${n.y + 20}" class="tag" text-anchor="end">${esc(n.tag)}</text>`);
  return { svg: out, h };
}

export function wrapText(text, size, weight, maxW, mono = false) {
  const words = String(text).split(" ");
  const lines = [];
  let line = "";
  for (const word of words) {
    const next = line ? `${line} ${word}` : word;
    if (line && textWidth(next, size, weight, mono) > maxW) {
      lines.push(line);
      line = word;
    } else line = next;
  }
  if (line) lines.push(line);
  return lines;
}

export const toneColor = { accent: color.accent, ok: color.ok, fail: color.fail, warn: color.warn };

import { esc, slugify } from "./util.mjs";

const KEY = /"(?:[^"\\]|\\.)*"(?=\s*:)/y;

function highlightJson(code) {
  return esc(code).replace(/(&quot;(?:[^&]|&(?!quot;))*?&quot;)(\s*:)?|(\b-?\d+(?:\.\d+)?\b)/g, (m, str, colon, num) => {
    if (str) return colon ? `<span class="tk-k">${str}</span>${colon}` : `<span class="tk-s">${str}</span>`;
    return `<span class="tk-n">${num}</span>`;
  });
}

function highlightShell(code) {
  return esc(code).replace(/(&quot;(?:[^&]|&(?!quot;))*?&quot;|&#39;[^&]*?&#39;|'[^']*')|(^|\s)(curl|jq|export)(?=\s)|(\s-[A-Za-z-]+)/gm, (m, str, lead, cmd, flag) => {
    if (str) return `<span class="tk-s">${str}</span>`;
    if (cmd) return `${lead}<span class="tk-k">${cmd}</span>`;
    return `<span class="tk-n">${flag}</span>`;
  });
}

export function codeBlock(code, lang, labels) {
  const body = lang === "json" ? highlightJson(code) : lang === "bash" || lang === "sh" ? highlightShell(code) : esc(code);
  return `<div class="code"><button type="button" class="copy" data-copy aria-label="${esc(labels.copy)}" title="${esc(labels.copy)}"><svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" stroke-width="1.75" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="9" y="9" width="11" height="11" rx="2.5"/><path d="M5 15V6.5A2.5 2.5 0 0 1 7.5 4H15"/></svg></button><pre tabindex="0"><code${lang ? ` class="lang-${lang}"` : ""}>${body}</code></pre></div>`;
}

export function inline(text, ctx = {}) {
  const parts = [];
  const stash = (html) => `\u0000${parts.push(html) - 1}\u0000`;
  let s = text.replace(/`([^`]+)`/g, (_, c) => stash(`<code>${esc(c)}</code>`));
  s = esc(s);
  s = s.replace(/\[([^\]]+)\]\(([^)]+)\)/g, (_, label, href) => {
    const target = ctx.resolve ? ctx.resolve(href) : { href, external: /^https?:/.test(href) };
    return `<a href="${esc(target.href)}"${target.external ? ' rel="noopener" target="_blank"' : ""}>${label}</a>`;
  });
  s = s.replace(/\*\*([^*]+)\*\*/g, "<strong>$1</strong>");
  return s.replace(/\u0000(\d+)\u0000/g, (_, i) => parts[Number(i)]);
}

export const cellsOf = (row) => row.trim().replace(/^\||\|$/g, "").split("|").map((c) => c.trim());

export function renderBlocks(src, ctx) {
  const lines = src.replace(/\r\n/g, "\n").split("\n");
  const out = [];
  const toc = [];
  let i = 0;
  const flushPara = (buf) => {
    if (buf.length) out.push(`<p>${inline(buf.join(" "), ctx)}</p>`);
    buf.length = 0;
  };
  const para = [];
  while (i < lines.length) {
    const line = lines[i];
    if (!line.trim()) {
      flushPara(para);
      i++;
      continue;
    }
    const fence = /^```(\w*)(?: .*)?$/.exec(line);
    if (fence) {
      flushPara(para);
      const code = [];
      i++;
      while (i < lines.length && !/^```/.test(lines[i])) code.push(lines[i++]);
      i++;
      out.push(codeBlock(code.join("\n"), fence[1], ctx.labels));
      continue;
    }
    const note = /^:::(\w+)\s*(.*)$/.exec(line);
    if (note) {
      flushPara(para);
      const body = [];
      i++;
      while (i < lines.length && lines[i] !== ":::") body.push(lines[i++]);
      i++;
      if (note[1] === "box") {
        const id = `box-${slugify(note[2])}`;
        out.push(`<section class="box" aria-labelledby="${id}"><p class="box-title" id="${id}">${inline(note[2], ctx)}</p>${renderBlocks(body.join("\n"), ctx).html}</section>`);
        continue;
      }
      out.push(`<aside class="note note-${note[1]}"><svg class="note-icon" viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="1.75" stroke-linecap="round" aria-hidden="true"><circle cx="12" cy="12" r="9"/><path d="M12 11v5"/><circle cx="12" cy="7.75" r=".6" fill="currentColor"/></svg><div><p class="note-title">${inline(note[2], ctx)}</p>${renderBlocks(body.join("\n"), ctx).html}</div></aside>`);
      continue;
    }
    const raw = /^<(div|figure|section|ul|table|nav|aside)[\s>]/.exec(line);
    if (raw) {
      flushPara(para);
      const block = [];
      while (i < lines.length && lines[i].trim()) block.push(lines[i++]);
      out.push(block.join("\n"));
      continue;
    }
    if (/^\|.*\|$/.test(line) && /^\|(\s*:?-+:?\s*\|)+$/.test(lines[i + 1] ?? "")) {
      flushPara(para);
      const head = cellsOf(line);
      const rows = [];
      i += 2;
      while (i < lines.length && /^\|.*\|$/.test(lines[i])) rows.push(cellsOf(lines[i++]));
      out.push(`<div class="table" role="region" aria-label="${esc(head.join(", "))}" tabindex="0"><table><thead><tr>${head.map((c) => `<th scope="col">${inline(c, ctx)}</th>`).join("")}</tr></thead><tbody>${rows.map((r) => `<tr>${r.map((c) => `<td>${inline(c, ctx)}</td>`).join("")}</tr>`).join("")}</tbody></table></div>`);
      continue;
    }
    const h = /^(#{2,4})\s+(.*?)(?:\s+\{#([\w-]+)\})?$/.exec(line);
    if (h) {
      flushPara(para);
      const level = h[1].length;
      const id = h[3] ?? slugify(h[2]);
      if (level <= 3) toc.push({ level, id, title: h[2] });
      out.push(`<h${level} id="${id}"><a class="anchor" href="#${id}" aria-label="${esc(h[2])}">#</a>${inline(h[2], ctx)}</h${level}>`);
      i++;
      continue;
    }
    if (/^\s*[-*]\s+/.test(line)) {
      flushPara(para);
      const items = [];
      while (i < lines.length && /^\s*[-*]\s+/.test(lines[i])) items.push(lines[i++].replace(/^\s*[-*]\s+/, ""));
      out.push(`<ul>${items.map((it) => `<li>${inline(it, ctx)}</li>`).join("")}</ul>`);
      continue;
    }
    if (/^\d+\.\s+/.test(line)) {
      flushPara(para);
      const items = [];
      while (i < lines.length && /^\d+\.\s+/.test(lines[i])) items.push(lines[i++].replace(/^\d+\.\s+/, ""));
      out.push(`<ol>${items.map((it) => `<li>${inline(it, ctx)}</li>`).join("")}</ol>`);
      continue;
    }
    const label = /^\*\*(.+?)\*\*$/.exec(line);
    if (label) {
      flushPara(para);
      out.push(`<p class="code-label">${inline(label[1], ctx)}</p>`);
      i++;
      continue;
    }
    para.push(line.trim());
    i++;
  }
  flushPara(para);
  return { html: out.join("\n"), toc };
}

export function splitSections(body, level = 2) {
  const marker = new RegExp(`^${"#".repeat(level)} (.*)$`, "gm");
  const first = body.search(marker);
  const intro = first === -1 ? body : body.slice(0, first);
  const sections = [];
  if (first !== -1) {
    const parts = body.slice(first).split(new RegExp(`^(?=${"#".repeat(level)} )`, "m"));
    for (const part of parts) {
      const nl = part.indexOf("\n");
      const heading = part.slice(level + 1, nl === -1 ? undefined : nl).trim();
      sections.push({ heading, body: nl === -1 ? "" : part.slice(nl + 1) });
    }
  }
  return { intro, sections };
}

export function paragraphsOf(src) {
  return src.split(/\n\s*\n/).map((p) => p.trim()).filter(Boolean);
}

export function plainText(src) {
  return src.replace(/```[\s\S]*?```/g, " ").replace(/`([^`]+)`/g, "$1").replace(/\[([^\]]+)\]\([^)]+\)/g, "$1").replace(/[*#>:]/g, "").replace(/\s+/g, " ").trim();
}

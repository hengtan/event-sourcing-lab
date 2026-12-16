export const unescape = (s) => s.replace(/&lt;/g, "<").replace(/&gt;/g, ">").replace(/&quot;/g, '"').replace(/&#39;/g, "'").replace(/&amp;/g, "&");

export function htmlBlockToMarkdown(html) {
  return unescape(html
    .replace(/<h([2-4])[^>]*>([\s\S]*?)<\/h\1>/g, (_, n, t) => `\n\n${"#".repeat(Number(n))} ${t.trim()}\n\n`)
    .replace(/<li[^>]*>([\s\S]*?)<\/li>/g, (_, t) => `\n- ${t.trim()}`)
    .replace(/<code>([\s\S]*?)<\/code>/g, "`$1`")
    .replace(/<[^>]+>/g, ""))
    .replace(/\n{3,}/g, "\n\n")
    .trim();
}

/**
 * Turns a content body into the Markdown copy of its page. Build syntax (@figure, ::: notes, HTML blocks,
 * heading anchors and internal link targets such as decision:slug) is rewritten line by line, the same way
 * renderBlocks reads it, so a fenced code block is copied byte for byte and never rewritten.
 */
export function toMarkdown({ title, lead, body, resolve, figure }) {
  const relink = (line) => line.replace(/\]\(([^)\s]+)\)/g, (m, target) => (/^(#|\/|https?:)/.test(target) ? m : `](${resolve(target).href})`));
  const convert = (lines) => {
    const out = [];
    for (let i = 0; i < lines.length; i++) {
      const line = lines[i];
      if (/^```/.test(line)) {
        out.push(line);
        while (++i < lines.length && !/^```/.test(lines[i])) out.push(lines[i]);
        if (i < lines.length) out.push(lines[i]);
        continue;
      }
      const fig = /^@figure ([\w-]+)$/.exec(line);
      if (fig) {
        out.push(figure(fig[1]));
        continue;
      }
      const note = /^:::(\w+)\s*(.*)$/.exec(line);
      if (note) {
        const inner = [];
        while (++i < lines.length && lines[i] !== ":::") inner.push(lines[i]);
        out.push(`> **${relink(note[2])}**`, ">", ...convert(inner).map((l) => (l.trim() ? `> ${l}` : ">")));
        continue;
      }
      if (/^<(div|figure|section|ul|table|nav|aside)[\s>]/.test(line)) {
        const block = [line];
        while (i + 1 < lines.length && lines[i + 1].trim()) block.push(lines[++i]);
        out.push(relink(htmlBlockToMarkdown(block.join("\n"))));
        continue;
      }
      out.push(relink(line.replace(/\s+\{#[\w-]+\}$/, "")));
    }
    return out;
  };
  const lines = [];
  let fenced = false;
  for (const line of convert(body.replace(/\r\n/g, "\n").split("\n"))) {
    if (/^```/.test(line)) fenced = !fenced;
    if (!fenced && !line.trim() && !lines.at(-1)?.trim()) continue;
    lines.push(line);
  }
  return `# ${title.replace(/\*\*/g, "")}\n\n${lead}\n\n${lines.join("\n").trim()}\n`;
}

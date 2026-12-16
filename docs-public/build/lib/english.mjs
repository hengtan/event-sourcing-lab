export const CALQUES = [
  [/\banswer(?:s|ed|ing)?(?: is| was)?(?: with)?(?: an?)? [1-5]\d\d\b/i, "an API returns or responds with a status, it doesn't answer one"],
  [/\brefus(?:e|es|ed|ing|al|als)\b/i, "use reject, decline or won't (rejection for the noun)"],
  [/\bdivergen(?:ce|ces|t)\b/i, "use discrepancy (or mismatch)"],
  [/\bonly grows?\b/i, "use append-only, or only ever increases for a counter"],
  [/\bswitch(?:es|ed|ing)? (?:on|off)\b/i, "use enable or disable"],
];

const PROSE_KEYS = new Set(["title", "short", "lead"]);

function splitFront(markdown) {
  const text = markdown.replace(/\r\n/g, "\n");
  const m = /^---\n([\s\S]*?)\n---\n/.exec(text);
  if (!m) return { front: [], body: text };
  const lines = m[1].split("\n");
  const blank = "\n".repeat(m[0].split("\n").length - 1);
  return { front: lines, body: blank + text.slice(m[0].length) };
}

function frontProse(lines) {
  let key = null;
  return lines.map((line) => {
    const kv = /^([A-Za-z]\w*):\s*(.*)$/.exec(line);
    if (kv) { key = kv[1]; return PROSE_KEYS.has(key) ? kv[2] : ""; }
    const item = /^\s+-\s+(.*)$/.exec(line);
    if (item && key === "links") return item[1].split("|")[0];
    return "";
  });
}

function frontFacts(lines) {
  let key = null;
  const out = [];
  for (const line of lines) {
    const kv = /^([A-Za-z]\w*):\s*(.*)$/.exec(line);
    if (kv) { key = kv[1]; out.push(PROSE_KEYS.has(key) ? `${key}:` : line); continue; }
    const item = /^\s+-\s+(.*)$/.exec(line);
    if (item) out.push(`${key}: ${key === "links" ? item[1].split("|").slice(1).join("|").trim() : item[1]}`);
  }
  return out;
}

const keepLines = (m) => m.replace(/[^\n]/g, "");

export function prose(markdown) {
  const { front, body } = splitFront(markdown);
  const head = frontProse(front);
  const lines = body.split("\n");
  for (let i = 0; i < head.length; i++) lines[i + 1] = head[i];
  return lines.join("\n")
    .replace(/^(```|~~~)[^\n]*\n[\s\S]*?^\1[^\n]*$/gm, keepLines)
    .replace(/<code>[\s\S]*?<\/code>/g, keepLines)
    .replace(/`[^`\n]*`/g, "")
    .replace(/\]\([^)\s]*\)/g, "]")
    .replace(/<[^>\n]+>/g, " ")
    .replace(/\{#[^}\s]+\}/g, "");
}

export function calques(markdown) {
  const found = [];
  prose(markdown).split("\n").forEach((line, i) => {
    for (const [re, fix] of CALQUES) {
      const m = re.exec(line);
      if (m) found.push({ line: i + 1, text: m[0], fix });
    }
  });
  return found;
}

const tally = (items) => {
  const counts = new Map();
  for (const it of items) counts.set(it, (counts.get(it) ?? 0) + 1);
  return counts;
};

export function facts(markdown) {
  const { front, body: text } = splitFront(markdown);
  const fences = [...text.matchAll(/^(```|~~~)[^\n]*\n[\s\S]*?^\1[^\n]*$/gm)].map((m) => m[0]);
  const withoutFences = text.replace(/^(```|~~~)[^\n]*\n[\s\S]*?^\1[^\n]*$/gm, "");
  const code = [...withoutFences.matchAll(/`[^`\n]*`/g)].map((m) => m[0]);
  const links = [...withoutFences.matchAll(/\]\(([^)\s]*)\)|\bhref="([^"]*)"/g)].map((m) => m[1] ?? m[2]);
  const ids = [...withoutFences.matchAll(/\{#([^}\s]+)\}/g)].map((m) => m[1]);
  const numbers = [...prose(markdown).matchAll(/\d[\d,.]*\d|\d/g)].map((m) => m[0]);
  return { frontmatter: frontFacts(front), fences, code, links, ids, numbers };
}

export function factChanges(before, after) {
  const a = facts(before);
  const b = facts(after);
  const changes = [];
  for (const kind of Object.keys(a)) {
    const was = tally(a[kind]);
    const now = tally(b[kind]);
    for (const key of new Set([...was.keys(), ...now.keys()])) {
      const diff = (now.get(key) ?? 0) - (was.get(key) ?? 0);
      if (diff < 0) changes.push(`${kind}: lost ${-diff} x ${JSON.stringify(key)}`);
      if (diff > 0) changes.push(`${kind}: gained ${diff} x ${JSON.stringify(key)}`);
    }
  }
  return changes;
}

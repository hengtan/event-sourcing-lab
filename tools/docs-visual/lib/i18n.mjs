export const languages = ["en", "pt"];

const required = new Set(["title", "subtitle", "description", "label", "detail", "lines", "tag", "divider", "text", "question", "head", "note"]);
const optional = new Set(["code", "doc", "see", "run"]);

const names = new Set(["BFF", "Identity", "Accounts", "Transfers", "Ledger", "Redis", "MongoDB", "EventStoreDB", "Kafka", "Postgres", "Mailpit", "FakeBank", "AgentTools", "Orders", "Inventory", "Account", "Keycloak", "HTTPS", "TOTP", "JWT", "SSE", "MCP"]);

const keepAsIs = (text) => names.has(text) || !/[A-Za-z]/.test(text) || /^[A-Z][a-z0-9]+([A-Z][A-Za-z0-9]*)+$/.test(text);

const isText = (key) => required.has(key) || optional.has(key);

function collect(node, found, key) {
  if (typeof node === "string") {
    if (key && isText(key)) found.add(JSON.stringify([key, node]));
  } else if (Array.isArray(node)) {
    for (const item of node) collect(item, found, key);
  } else if (node && typeof node === "object") {
    for (const [k, v] of Object.entries(node)) {
      if (k === "pt" || k === "sources") continue;
      if (k === "legend" && v && typeof v === "object") for (const s of Object.values(v)) found.add(JSON.stringify(["legend", s]));
      else collect(v, found, k);
    }
  }
}

function apply(node, map, key, name, used) {
  if (typeof node === "string") {
    if (!key || !(isText(key) || key === "legend")) return node;
    if (Object.hasOwn(map, node)) {
      used.add(node);
      return map[node];
    }
    if (optional.has(key) || keepAsIs(node)) return node;
    throw new Error(`${name}: no Portuguese text for ${key} "${node}"`);
  }
  if (Array.isArray(node)) return node.map((x) => apply(x, map, key, name, used));
  if (node && typeof node === "object") {
    const out = {};
    for (const [k, v] of Object.entries(node)) {
      if (k === "pt") continue;
      if (k === "sources") out[k] = v;
      else if (k === "legend" && v && typeof v === "object") out[k] = Object.fromEntries(Object.entries(v).map(([kind, s]) => [kind, apply(s, map, "legend", name, used)]));
      else out[k] = apply(v, map, k, name, used);
    }
    return out;
  }
  return node;
}

export function localize(d, lang, name, extraKnown = []) {
  if (lang === "en") {
    const { pt, ...rest } = d;
    return { ...rest, lang };
  }
  const map = d.pt;
  if (!map || typeof map !== "object") throw new Error(`${name}: no "pt" map for the Portuguese version`);
  const used = new Set(extraKnown.filter((t) => Object.hasOwn(map, t)));
  const out = apply(d, map, undefined, name, used);
  const stale = Object.keys(map).filter((k) => !used.has(k));
  if (stale.length) throw new Error(`${name}: "pt" has entries that match no text: ${stale.map((s) => `"${s}"`).join(", ")}`);
  return { ...out, lang, dict: map };
}

export function untranslatedCode(d) {
  const found = new Set();
  collect(d, found);
  const map = d.pt ?? {};
  return [...found].map((s) => JSON.parse(s)).filter(([k, v]) => optional.has(k) && !Object.hasOwn(map, v)).map(([, v]) => v);
}

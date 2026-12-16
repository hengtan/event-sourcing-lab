import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { existsSync, readFileSync, readdirSync, statSync } from "node:fs";
import { dirname, join, relative } from "node:path";
import { fileURLToPath } from "node:url";

export const PUBLIC = join(dirname(fileURLToPath(import.meta.url)), "../..");
export const REPO = join(PUBLIC, "..");
export const sha = (data) => createHash("sha256").update(data).digest("hex");
export const esc = (s) => String(s).replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
export const slugify = (s) => s.toLowerCase().normalize("NFD").replace(/[̀-ͯ]/g, "").replace(/[^a-z0-9]+/g, "-").replace(/^-|-$/g, "");

export function parseFrontmatter(raw, file = "") {
  const m = /^---\n([\s\S]*?)\n---\n?([\s\S]*)$/.exec(raw.replace(/\r\n/g, "\n"));
  if (!m) throw new Error(`${file}: missing frontmatter`);
  const data = {};
  let key = null;
  for (const line of m[1].split("\n")) {
    if (!line.trim()) continue;
    const item = /^\s+-\s+(.*)$/.exec(line);
    if (item) {
      if (!key) throw new Error(`${file}: list item without key`);
      (data[key] ??= []).push(unquote(item[1]));
      continue;
    }
    const kv = /^([A-Za-z][\w]*):\s*(.*)$/.exec(line);
    if (!kv) throw new Error(`${file}: cannot read frontmatter line "${line}"`);
    key = kv[1];
    data[key] = kv[2] === "" ? [] : unquote(kv[2]);
  }
  return { data, body: m[2] };
}

const unquote = (v) => {
  const t = v.trim();
  return /^".*"$/.test(t) || /^'.*'$/.test(t) ? t.slice(1, -1) : t;
};

const JUNK = new Set([".DS_Store", "Thumbs.db"]);

function gitFiles(path) {
  try {
    const out = execFileSync("git", ["ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", relative(REPO, path) || "."], { cwd: REPO, encoding: "utf8", stdio: ["ignore", "pipe", "ignore"] });
    const files = out.split("\0").filter(Boolean).map((f) => join(REPO, f)).filter((f) => existsSync(f)).sort();
    return files.length ? files : null;
  } catch { return null; }
}

function walkManual(path, out) {
  for (const name of readdirSync(path).sort()) {
    if (JUNK.has(name) || ["bin", "obj", "node_modules", ".git", "dist", "build", "test-results"].includes(name)) continue;
    const child = join(path, name);
    if (statSync(child).isDirectory()) walkManual(child, out);
    else out.push(child);
  }
  return out;
}

export function walkFiles(path) {
  if (statSync(path).isFile()) return [path];
  return gitFiles(path) ?? walkManual(path, []);
}

export const DEPENDENCY_MANIFEST = /(\.csproj|packages\.lock\.json|package-lock\.json)$/i;

export function hashSource(rel) {
  const abs = join(REPO, rel);
  if (!existsSync(abs)) return null;
  const folder = statSync(abs).isDirectory();
  const files = walkFiles(abs).filter((f) => !(folder && DEPENDENCY_MANIFEST.test(f)));
  const h = createHash("sha256");
  for (const f of files) {
    const buf = readFileSync(f);
    const text = /\.(png|jpe?g|gif|webp|ico|woff2?|zip)$/i.test(f) ? buf : Buffer.from(buf.toString("utf8").replace(/\r\n/g, "\n"));
    h.update(relative(REPO, f)).update("\0").update(text).update("\0");
  }
  return h.digest("hex");
}

export const repoUrl = "https://github.com/hengtan/event-sourcing-lab";
export const demoUrl = "https://lab.mocktstudio.com";

export function repoLink(path) {
  const abs = join(REPO, path);
  const dir = existsSync(abs) && statSync(abs).isDirectory();
  return `${repoUrl}/${dir ? "tree" : "blob"}/main/${path}`;
}

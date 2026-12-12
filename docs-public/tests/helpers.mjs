import { execFileSync } from "node:child_process";
import { mkdtempSync, readFileSync, readdirSync, statSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import { createHash } from "node:crypto";

export const PUBLIC = fileURLToPath(new URL("..", import.meta.url));

export function buildInto(env = {}) {
  const out = mkdtempSync(join(tmpdir(), "docs-public-"));
  execFileSync("node", [join(PUBLIC, "build/build.mjs")], { env: { ...process.env, DOCS_PUBLIC_OUT: out, DOCS_PUBLIC_BASE: "/docs/", ...env }, stdio: "pipe" });
  return out;
}

export function walk(dir, out = []) {
  for (const name of readdirSync(dir).sort()) {
    const p = join(dir, name);
    if (statSync(p).isDirectory()) walk(p, out);
    else out.push(p);
  }
  return out;
}

export const fingerprint = (dir) => {
  const h = createHash("sha256");
  for (const f of walk(dir)) h.update(relative(dir, f)).update("\0").update(readFileSync(f)).update("\0");
  return h.digest("hex");
};

export const textFiles = (dir) => walk(dir).filter((f) => /\.(html|css|js|json|svg|md)$/.test(f));

import { execFileSync } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { join, relative } from "node:path";
import { PUBLIC, REPO, walkFiles } from "./lib/util.mjs";
import { calques, factChanges } from "./lib/english.mjs";

export const ENGLISH_SCOPE = () => [
  "README.md",
  ...walkFiles(join(PUBLIC, "content/en")).filter((f) => f.endsWith(".md")).map((f) => relative(REPO, f)),
];

export function lint(files = ENGLISH_SCOPE()) {
  const found = [];
  for (const file of files) {
    for (const c of calques(readFileSync(join(REPO, file), "utf8"))) found.push(`${file}:${c.line}: "${c.text}": ${c.fix}`);
  }
  return found;
}

export function compareWith(base, files) {
  const changes = [];
  for (const file of files) {
    let before;
    try {
      before = execFileSync("git", ["show", `${base}:${file}`], { cwd: REPO, encoding: "utf8", stdio: ["ignore", "pipe", "ignore"] });
    } catch {
      changes.push(`${file}: not found at ${base}`);
      continue;
    }
    const path = join(REPO, file);
    if (!existsSync(path)) { changes.push(`${file}: deleted`); continue; }
    for (const c of factChanges(before, readFileSync(path, "utf8"))) changes.push(`${file}: ${c}`);
  }
  return changes;
}

function changedFiles(base) {
  const out = execFileSync("git", ["diff", "--name-only", base, "--", ...ENGLISH_SCOPE()], { cwd: REPO, encoding: "utf8" });
  return out.split("\n").filter(Boolean);
}

if (import.meta.url === `file://${process.argv[1]}`) {
  const [mode, ...rest] = process.argv.slice(2);
  if (mode === "lint") {
    const found = lint(rest.length ? rest : undefined);
    if (found.length) {
      console.error(`english: ${found.length} phrase(s) read as a translation (rules in AGENTS.md, "Inglês escrito como inglês"):`);
      for (const f of found) console.error(`  ${f}`);
      process.exit(1);
    }
    console.log("english: no calques found");
  } else if (mode === "facts") {
    const base = rest[0] ?? "origin/main";
    const files = rest.length > 1 ? rest.slice(1) : changedFiles(base);
    const changes = compareWith(base, files);
    if (changes.length) {
      console.error(`english: a prose rewrite changed facts against ${base}:`);
      for (const c of changes) console.error(`  ${c}`);
      process.exit(1);
    }
    console.log(`english: ${files.length} file(s) keep every number, code span, link target, heading id and frontmatter fact of ${base}`);
  } else {
    console.error("usage: node build/english.mjs lint [files...] | facts [base] [files...]   (paths relative to the repository root)");
    process.exit(2);
  }
}

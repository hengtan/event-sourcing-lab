import { execFileSync } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { join, relative } from "node:path";
import { PUBLIC, REPO, walkFiles } from "./lib/util.mjs";
import { calques, factChanges } from "./lib/english.mjs";

const ENGLISH_PATHS = ["README.md", relative(REPO, join(PUBLIC, "content/en"))];

export const ENGLISH_SCOPE = () => [
  ENGLISH_PATHS[0],
  ...walkFiles(join(REPO, ENGLISH_PATHS[1])).filter((f) => f.endsWith(".md")).map((f) => relative(REPO, f)),
];

export function lint(files = ENGLISH_SCOPE()) {
  const found = [];
  for (const file of files) {
    for (const c of calques(readFileSync(join(REPO, file), "utf8"))) found.push(`${file}:${c.line}: "${c.text}": ${c.fix}`);
  }
  return found;
}

const git = (repo, args) => execFileSync("git", args, { cwd: repo, encoding: "utf8", stdio: ["ignore", "pipe", "pipe"] });

export function mergeBase(base, repo = REPO) {
  try {
    return git(repo, ["merge-base", base, "HEAD"]).trim();
  } catch {
    throw new Error(`english: no common ancestor between ${base} and HEAD (fetch ${base} first)`);
  }
}

export function compareWith(commit, files, repo = REPO) {
  const changes = [];
  for (const file of files) {
    let before;
    try {
      before = git(repo, ["show", `${commit}:${file}`]);
    } catch {
      changes.push(`${file}: not found at ${commit}`);
      continue;
    }
    const path = join(repo, file);
    if (!existsSync(path)) { changes.push(`${file}: deleted`); continue; }
    for (const c of factChanges(before, readFileSync(path, "utf8"))) changes.push(`${file}: ${c}`);
  }
  return changes;
}

export function changedFiles(commit, repo = REPO) {
  return git(repo, ["diff", "--name-only", commit, "--", ...ENGLISH_PATHS]).split("\n").filter((f) => f.endsWith(".md"));
}

export function checkFacts(base, files, repo = REPO) {
  const commit = mergeBase(base, repo);
  const scope = files ?? changedFiles(commit, repo);
  return { commit, files: scope, changes: compareWith(commit, scope, repo) };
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
    let result;
    try {
      result = checkFacts(base, rest.length > 1 ? rest.slice(1) : undefined);
    } catch (err) {
      console.error(err.message);
      process.exit(2);
    }
    const { commit, files, changes } = result;
    const where = `${base} (merge base ${commit.slice(0, 12)})`;
    if (changes.length) {
      console.error(`english: a prose rewrite changed facts against ${where}:`);
      for (const c of changes) console.error(`  ${c}`);
      process.exit(1);
    }
    console.log(`english: ${files.length} file(s) keep every number, code span, link target, heading id and frontmatter fact of ${where}`);
  } else {
    console.error("usage: node build/english.mjs lint [files...] | facts [base] [files...]   (paths relative to the repository root)");
    process.exit(2);
  }
}

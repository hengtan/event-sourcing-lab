import { spawnSync } from "node:child_process";
import { mkdtempSync, readFileSync, writeFileSync, readdirSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { REPO, SITE, locales } from "../../scripts/lib.mjs";
import { stackIsUp } from "../examples/stack.mjs";

if (!(await stackIsUp())) {
  console.error("the snippet tests need the stack (make up-services up-transfers up-ledger)");
  process.exit(process.env.DOCS_SKIP_LIVE === "1" ? 0 : 1);
}

const fence = /^```(\w+) test\n([\s\S]*?)^```/gm;
const work = mkdtempSync(join(tmpdir(), "docs-snippets-"));
let ran = 0;

for (const locale of locales) {
  const dir = join(SITE, "content", locale);
  const bash = [];
  const ts = [];
  for (const file of readdirSync(dir).filter((f) => f.endsWith(".md")).sort()) {
    for (const [, lang, code] of readFileSync(join(dir, file), "utf8").matchAll(fence)) (lang === "bash" ? bash : ts).push({ file, code });
  }
  if (!bash.length) throw new Error(`${locale}: no executable bash snippet found`);
  const envOut = join(work, `${locale}.env`);
  const script = ["set -euo pipefail", ...bash.map((b) => b.code), `printf 'EMAIL=%s\\nPASSWORD=%s\\n' "$EMAIL" "$PASSWORD" > "${envOut}"`].join("\n");
  const scriptFile = join(work, `${locale}.sh`);
  writeFileSync(scriptFile, script);
  const shell = spawnSync("bash", [scriptFile], { encoding: "utf8", timeout: 120_000 });
  if (shell.status !== 0) {
    console.error(`${locale}: bash snippets failed (exit ${shell.status})\n${shell.stdout}\n${shell.stderr}`);
    process.exit(1);
  }
  const env = Object.fromEntries(readFileSync(envOut, "utf8").trim().split("\n").map((l) => l.split(/=(.*)/s).slice(0, 2)));
  console.log(`${locale}: ${bash.length} bash snippets ok`);
  ran += bash.length;

  if (ts.length) {
    const built = spawnSync("npm", ["run", "build"], { cwd: join(REPO, "clients/typescript"), encoding: "utf8" });
    if (built.status !== 0) {
      console.error(built.stdout, built.stderr);
      process.exit(1);
    }
    ts.forEach((snippet, i) => {
      const file = join(work, `${locale}-${i}.mts`);
      writeFileSync(file, snippet.code.replace('"@lab/api-client"', JSON.stringify(join(REPO, "clients/typescript/dist/index.js"))));
      const types = spawnSync(join(REPO, "clients/typescript/node_modules/.bin/tsc"), ["--noEmit", "--strict", "--skipLibCheck", "--target", "es2022", "--module", "nodenext", "--moduleResolution", "nodenext", "--types", "node", "--typeRoots", join(REPO, "clients/typescript/node_modules/@types"), file], { encoding: "utf8" });
      if (types.status !== 0) {
        console.error(`${locale}: TypeScript snippet ${i} does not type check\n${types.stdout}${types.stderr}`);
        process.exit(1);
      }
      const result = spawnSync(process.execPath, ["--experimental-strip-types", "--no-warnings", file], { encoding: "utf8", env: { ...process.env, ...env }, timeout: 60_000 });
      if (result.status !== 0) {
        console.error(`${locale}: TypeScript snippet ${i} from ${snippet.file} failed\n${result.stdout}\n${result.stderr}`);
        process.exit(1);
      }
      console.log(`${locale}: TypeScript snippet ${i} ok, printed ${result.stdout.trim()}`);
      ran += 1;
    });
  }
}
console.log(`ran ${ran} snippets`);

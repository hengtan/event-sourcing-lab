import { execFileSync } from "node:child_process";
import { mkdirSync, readdirSync } from "node:fs";
import { basename, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const root = resolve(fileURLToPath(new URL("..", import.meta.url)));
const contracts = resolve(root, "../../contracts/openapi");
const out = join(root, "src", "generated");
const cli = join(root, "node_modules", ".bin", "openapi-typescript");

mkdirSync(out, { recursive: true });
const files = readdirSync(contracts).filter((f) => f.endsWith(".json")).sort();
for (const file of files) {
  const name = basename(file, ".json");
  execFileSync(cli, [join(contracts, file), "--output", join(out, `${name}.ts`)], { stdio: "inherit" });
}
console.log(`generated ${files.length} service types in src/generated`);

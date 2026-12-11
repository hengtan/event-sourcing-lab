import { readFileSync } from "node:fs";

export default JSON.parse(readFileSync(new URL("./.generated/sidebars.json", import.meta.url), "utf8"));

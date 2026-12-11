import { existsSync, readFileSync, readdirSync, statSync } from "node:fs";
import { join, posix } from "node:path";
import { REPO, SITE, manifest } from "../../scripts/lib.mjs";

const base = (process.env.DOCS_BASE_URL ?? "/docs/").replace(/\/?$/, "/");
const root = join(SITE, "build");
const pages = [];
const walk = (dir) => {
  for (const name of readdirSync(dir)) {
    const path = join(dir, name);
    if (statSync(path).isDirectory()) walk(path);
    else if (name.endsWith(".html")) pages.push(path);
  }
};
walk(root);

const idsCache = new Map();
const idsOf = (file) => {
  if (!idsCache.has(file)) {
    const html = readFileSync(file, "utf8");
    idsCache.set(file, new Set([...html.matchAll(/\s(?:id|name)="([^"]+)"/g)].map((m) => m[1])));
  }
  return idsCache.get(file);
};

function fileFor(pathname) {
  const rel = decodeURIComponent(pathname.slice(base.length));
  for (const candidate of [rel, `${rel}.html`, posix.join(rel, "index.html")]) {
    const file = join(root, candidate);
    if (existsSync(file) && statSync(file).isFile()) return file;
  }
  return null;
}

const problems = [];
let checked = 0;
for (const page of pages) {
  const html = readFileSync(page, "utf8");
  const pageUrl = new URL(`http://x${base.slice(0, -1)}${page.slice(root.length).replace(/index\.html$/, "").replace(/\.html$/, "")}`);
  for (const [, attr, raw] of html.matchAll(/\s(href|src)="([^"]*)"/g)) {
    const href = raw.replace(/&amp;/g, "&");
    if (!href || /^(mailto:|tel:|data:|javascript:)/.test(href)) continue;
    checked++;
    if (/^https?:/.test(href)) {
      if (href.startsWith(manifest.repo)) {
        const m = /\/(?:blob|edit)\/main\/([^#?]+)/.exec(href);
        if (m && !existsSync(join(REPO, decodeURIComponent(m[1])))) problems.push(`${page.slice(root.length)}: ${href} points at a file that is not in the repository`);
      }
      continue;
    }
    const target = new URL(href, `http://x${pageUrl.pathname}`);
    if (!target.pathname.startsWith(base) && target.pathname !== base.slice(0, -1)) {
      problems.push(`${page.slice(root.length)}: ${href} leaves the site base ${base}`);
      continue;
    }
    const file = target.pathname === base.slice(0, -1) ? join(root, "index.html") : fileFor(target.pathname);
    if (!file) {
      problems.push(`${page.slice(root.length)}: ${href} does not exist in the build`);
      continue;
    }
    if (target.hash.length > 1 && file.endsWith(".html") && !idsOf(file).has(decodeURIComponent(target.hash.slice(1)))) {
      problems.push(`${page.slice(root.length)}: ${href} points at an anchor that does not exist`);
    }
  }
}
console.log(`checked ${checked} links in ${pages.length} pages`);
if (problems.length) {
  console.error([...new Set(problems)].join("\n"));
  process.exit(1);
}

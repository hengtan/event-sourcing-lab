import { createReadStream, existsSync, statSync } from "node:fs";
import { createServer, request } from "node:http";
import { extname, join, normalize } from "node:path";
import { SITE, manifest } from "../scripts/lib.mjs";

const base = (process.env.DOCS_BASE_URL ?? "/docs/").replace(/\/?$/, "/");
const root = join(SITE, "build");
const port = Number(process.env.PORT ?? 4180);
const types = { ".html": "text/html; charset=utf-8", ".js": "text/javascript", ".css": "text/css", ".json": "application/json", ".svg": "image/svg+xml", ".png": "image/png", ".woff2": "font/woff2", ".xml": "application/xml", ".txt": "text/plain; charset=utf-8" };

function resolveFile(pathname) {
  const clean = normalize(decodeURIComponent(pathname)).replace(/^(\.\.[/\\])+/, "");
  for (const candidate of [clean, `${clean}.html`, join(clean, "index.html")]) {
    const file = join(root, candidate);
    if (file.startsWith(root) && existsSync(file) && statSync(file).isFile()) return file;
  }
  return null;
}

createServer((req, res) => {
  const url = new URL(req.url, "http://x");
  const proxied = /^\/api\/([a-z]+)(\/.*)?$/.exec(url.pathname);
  if (proxied && manifest.servicePorts[proxied[1]]) {
    const upstream = request({ host: "127.0.0.1", port: manifest.servicePorts[proxied[1]], path: `${proxied[2] ?? "/"}${url.search}`, method: req.method, headers: { ...req.headers, host: `localhost:${manifest.servicePorts[proxied[1]]}`, origin: process.env.FRONT_ORIGIN ?? "http://localhost:5173" } }, (up) => {
      res.writeHead(up.statusCode ?? 502, up.headers);
      up.pipe(res);
    });
    upstream.on("error", () => {
      res.writeHead(502, { "content-type": "application/problem+json" });
      res.end(JSON.stringify({ title: "upstream_unavailable", status: 502 }));
    });
    req.pipe(upstream);
    return;
  }
  if (!url.pathname.startsWith(base) && url.pathname !== base.slice(0, -1)) {
    res.writeHead(url.pathname === "/" ? 302 : 404, url.pathname === "/" ? { location: base } : {});
    res.end();
    return;
  }
  const file = resolveFile(url.pathname.slice(base.length - 1) || "/");
  if (!file) {
    res.writeHead(404, { "content-type": "text/html; charset=utf-8" });
    createReadStream(join(root, "404.html")).pipe(res);
    return;
  }
  res.writeHead(200, { "content-type": types[extname(file)] ?? "application/octet-stream" });
  createReadStream(file).pipe(res);
}).listen(port, () => console.log(`docs on http://localhost:${port}${base}`));

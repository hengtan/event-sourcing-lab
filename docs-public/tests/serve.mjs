import { createServer } from "node:http";
import { createReadStream, existsSync, readFileSync, statSync } from "node:fs";
import { extname, join, normalize } from "node:path";
import { fileURLToPath } from "node:url";

const here = fileURLToPath(new URL(".", import.meta.url));
const DIST = process.env.DOCS_PUBLIC_OUT ?? join(here, "../dist");
const BASE = (process.env.DOCS_PUBLIC_BASE ?? "/docs/").replace(/\/?$/, "/");
const PORT = Number(process.env.PORT ?? 4173);
const MOCK = process.env.MOCK_BFF === "1";
const CSP = readFileSync(join(here, "../deploy/csp.txt"), "utf8");
const types = { ".html": "text/html; charset=utf-8", ".css": "text/css", ".js": "text/javascript", ".json": "application/json", ".svg": "image/svg+xml", ".png": "image/png", ".woff2": "font/woff2", ".md": "text/markdown; charset=utf-8", ".txt": "text/plain; charset=utf-8" };

const readBody = (req) => new Promise((ok) => { let b = ""; req.on("data", (c) => (b += c)); req.on("end", () => ok(b)); });
const json = (res, status, body, headers = {}) => { res.writeHead(status, { "content-type": "application/json", ...headers }); res.end(JSON.stringify(body)); };

async function mock(req, res, url) {
  const signed = /lab_session=ok/.test(req.headers.cookie ?? "");
  const csrf = req.headers["x-lab-csrf"] === "1";
  if (url.pathname === "/bff/session") {
    if (req.method === "GET") return signed ? json(res, 200, { customerId: "c1", tenantId: "default", email: "visitor@example.com", roles: ["customer"] }) : json(res, 401, { title: "bff.no_session" });
    if (!csrf) return json(res, 403, { title: "csrf.rejected" });
    if (req.method === "DELETE") { res.writeHead(204, { "set-cookie": "lab_session=; Path=/; Max-Age=0" }); return res.end(); }
    const body = JSON.parse((await readBody(req)) || "{}");
    if (body.email === "limited@example.com") return json(res, 429, { title: "rate_limited" }, { "retry-after": "30" });
    if (body.password !== "visitor-password") return json(res, 401, { title: "identity.invalid_credentials" });
    return json(res, 200, { customerId: "c1", tenantId: "default", email: body.email, roles: ["customer"] }, { "set-cookie": "lab_session=ok; Path=/; HttpOnly; SameSite=Strict" });
  }
  if (url.pathname.startsWith("/api/")) {
    if (!signed) return json(res, 401, { title: "unauthorized" });
    if (!csrf && req.method !== "GET") return json(res, 403, { title: "csrf.rejected" });
    if (req.method === "GET") return json(res, 200, [{ accountId: "a1", currency: "BRL", balance: 1000 }]);
    return json(res, 201, { accountId: "a2", currency: "BRL", balance: 0 });
  }
  return false;
}

createServer(async (req, res) => {
  const url = new URL(req.url, "http://x");
  if (MOCK) { const r = await mock(req, res, url); if (r !== false) return; }
  let p = url.pathname;
  if (p === "/") { res.writeHead(302, { location: BASE }); return res.end(); }
  if (!p.startsWith(BASE)) { res.writeHead(404); return res.end("not found"); }
  p = decodeURIComponent(p.slice(BASE.length));
  let file = normalize(join(DIST, p));
  if (!file.startsWith(DIST)) { res.writeHead(403); return res.end(); }
  if (existsSync(file) && statSync(file).isDirectory()) file = join(file, "index.html");
  if (!existsSync(file)) { res.writeHead(404, { "content-type": types[".html"] }); return createReadStream(join(DIST, "404.html")).pipe(res); }
  res.writeHead(200, { "content-type": types[extname(file)] ?? "application/octet-stream", "cache-control": "no-store", "content-security-policy": CSP, "x-content-type-options": "nosniff" });
  createReadStream(file).pipe(res);
}).listen(PORT, "127.0.0.1", () => console.log(`docs-public on http://127.0.0.1:${PORT}${BASE}${MOCK ? " (mock BFF)" : ""}`));

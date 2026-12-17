import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import { chmodSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { request } from "node:https";
import { request as plainRequest } from "node:http";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { after, before, describe, it } from "node:test";

const repo = resolve(dirname(fileURLToPath(import.meta.url)), "../../..");
const prefix = process.env.EDGE_TEST_PREFIX ?? `lab-edge-test-${process.pid}`;
const marker = "edge-test-index-page";
const started = [];
const made = [];

after(() => {
  for (const name of started) {
    try {
      execFileSync("docker", ["rm", "-f", name], { stdio: "ignore" });
    } catch {}
  }
  made.forEach((dir) => rmSync(dir, { recursive: true, force: true }));
});

function scratch(label) {
  const dir = realpathSync(mkdtempSync(join(tmpdir(), `edge-assets-${label}-`)));
  made.push(dir);
  return dir;
}

function site() {
  const root = scratch("site");
  chmodSync(root, 0o755);
  mkdirSync(join(root, "assets"), { mode: 0o755 });
  writeFileSync(join(root, "index.html"), `<!doctype html><title>${marker}</title><script type="module" src="/assets/index-NEW.js"></script>`);
  writeFileSync(join(root, "assets", "index-NEW.js"), "export const screen = 1;\n");
  return root;
}

function docker(args) {
  return execFileSync("docker", args, { encoding: "utf8" }).trim();
}

function start(name, args) {
  const container = `${prefix}-${name}`;
  spawnSync("docker", ["rm", "-f", container], { stdio: "ignore" });
  started.push(container);
  docker(["run", "-d", "--name", container, ...args]);
  return container;
}

function hostPort(container, port) {
  return Number(docker(["port", container, `${port}/tcp`]).split("\n")[0].split(":").pop());
}

const TLS_NAME = "lab.example.com";
let trustedCertificate;

function get(base, path) {
  const url = new URL(path, base);
  const https = url.protocol === "https:";
  const send = https ? request : plainRequest;
  const tls = https ? { ca: trustedCertificate, servername: TLS_NAME } : {};
  return new Promise((done, fail) => {
    const req = send(url, { ...tls, headers: { "Accept-Encoding": "identity" } }, (res) => {
      let body = "";
      res.setEncoding("utf8");
      res.on("data", (chunk) => (body += chunk));
      res.on("end", () => done({ status: res.statusCode, headers: res.headers, body }));
    });
    req.on("error", fail);
    req.setTimeout(5000, () => req.destroy(new Error(`timeout on ${url}`)));
    req.end();
  });
}

async function ready(base, container) {
  const deadline = Date.now() + 60_000;
  let last;
  while (Date.now() < deadline) {
    try {
      const res = await get(base, "/");
      if (res.status === 200) return;
      last = new Error(`status ${res.status}`);
    } catch (error) {
      last = error;
    }
    await new Promise((r) => setTimeout(r, 250));
  }
  const logs = spawnSync("docker", ["logs", "--tail", "40", container], { encoding: "utf8" });
  throw new Error(`${container} did not answer: ${last?.message}\n${logs.stdout}${logs.stderr}`);
}

function selfSigned() {
  const dir = scratch("tls");
  execFileSync("openssl", ["req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1", "-subj", `/CN=${TLS_NAME}`, "-addext", `subjectAltName=DNS:${TLS_NAME}`, "-keyout", join(dir, "privkey.pem"), "-out", join(dir, "fullchain.pem")], { stdio: "ignore" });
  trustedCertificate = readFileSync(join(dir, "fullchain.pem"));
  return dir;
}

const servers = {
  "VPS edge Caddy (deploy/vps/edge/Caddyfile)": () => {
    const root = site();
    const container = start("vps-caddy", [
      "-p", "127.0.0.1::80",
      "-e", "STUDY_BASIC_AUTH_USER=edge-test",
      "-v", `${join(repo, "deploy/vps/edge/Caddyfile")}:/etc/caddy/Caddyfile:ro`,
      "-v", `${root}:/srv/lab-web:ro`,
      "--entrypoint", "sh",
      "caddy:2-alpine",
      "-c", "export STUDY_BASIC_AUTH_HASH=\"$(caddy hash-password --plaintext edge-test)\" && exec caddy run --config /etc/caddy/Caddyfile --adapter caddyfile",
    ]);
    return { container, base: `http://127.0.0.1:${hostPort(container, 80)}` };
  },
  "Console Caddy (clients/web/deploy/Caddyfile)": () => {
    const root = site();
    const container = start("web-caddy", [
      "-p", "127.0.0.1::80",
      "-e", "LAB_WEB_HOST=:80",
      "-v", `${join(repo, "clients/web/deploy/Caddyfile")}:/etc/caddy/Caddyfile:ro`,
      "-v", `${root}:/srv/lab-web:ro`,
      "caddy:2-alpine",
    ]);
    return { container, base: `http://127.0.0.1:${hostPort(container, 80)}` };
  },
  "Console nginx (clients/web/deploy/nginx.conf)": () => {
    const root = site();
    const tls = selfSigned();
    const container = start("web-nginx", [
      "-p", "127.0.0.1::443",
      "--add-host", "bff:127.0.0.1",
      "-v", `${join(repo, "clients/web/deploy/nginx.conf")}:/etc/nginx/conf.d/default.conf:ro`,
      "-v", `${join(repo, "clients/web/deploy/security-headers.conf")}:/etc/nginx/snippets/lab-web-security-headers.conf:ro`,
      "-v", `${tls}:/etc/ssl/lab:ro`,
      "-v", `${root}:/srv/lab-web:ro`,
      "nginx:1.27-alpine",
    ]);
    return { container, base: `https://127.0.0.1:${hostPort(container, 443)}` };
  },
};

for (const [label, boot] of Object.entries(servers)) {
  describe(label, () => {
    let base;
    before(async () => {
      const server = boot();
      base = server.base;
      await ready(base, server.container);
    });

    it("serves a chunk that exists as JavaScript, cached for a year", async () => {
      const res = await get(base, "/assets/index-NEW.js");
      assert.equal(res.status, 200);
      assert.match(res.headers["content-type"] ?? "", /javascript/);
      assert.equal(res.headers["cache-control"], "public, max-age=31536000, immutable");
    });

    it("answers a chunk a deploy removed with a 404 no cache keeps, never with the page", async () => {
      const res = await get(base, "/assets/StockScreen-OLDHASH.js");
      assert.equal(res.status, 404);
      assert.equal(res.headers["cache-control"], "no-store");
      assert.doesNotMatch(res.headers["content-type"] ?? "", /javascript/);
      assert.ok(!res.body.includes(marker), "a missing chunk must not come back as index.html");
    });

    it("still answers a screen route with the page, never cached", async () => {
      const res = await get(base, "/operations/stock");
      assert.equal(res.status, 200);
      assert.ok(res.body.includes(marker));
      assert.equal(res.headers["cache-control"], "no-store");
    });
  });
}

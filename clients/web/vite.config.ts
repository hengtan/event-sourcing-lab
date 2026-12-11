import react from "@vitejs/plugin-react";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { type Plugin } from "vite";
import { defineConfig } from "vitest/config";
import { baseSecurityHeaders, buildCsp } from "./src/lib/security/csp";

const inlineScripts = /<script(?![^>]*\bsrc=)[^>]*>([\s\S]*?)<\/script>/gi;

function devCsp(): Plugin {
  return {
    name: "lab-dev-csp",
    apply: "serve",
    configureServer(server) {
      const indexPath = fileURLToPath(new URL("./index.html", import.meta.url));
      server.middlewares.use(async (req, res, next) => {
        const path = (req.url ?? "").split("?")[0];
        if (path === "/" || path === "/index.html") {
          const html = await server.transformIndexHtml(path, readFileSync(indexPath, "utf8"));
          const hashes = [...html.matchAll(inlineScripts)].map((m) => `sha256-${createHash("sha256").update(m[1] ?? "").digest("base64")}`);
          res.setHeader("Content-Security-Policy", buildCsp({ development: true, scriptHashes: hashes }));
        }
        next();
      });
    },
  };
}

const bffTarget = process.env.BFF_URL ?? "http://localhost:5094";

const proxy = {
  "/bff": { target: bffTarget, changeOrigin: false },
  "/api": {
    target: bffTarget,
    changeOrigin: false,
    configure: (server: { on(event: "proxyRes", listener: (res: { headers: Record<string, unknown> }) => void): void }) => {
      server.on("proxyRes", (res) => {
        res.headers["x-accel-buffering"] = "no";
      });
    },
  },
};

export default defineConfig(() => {
  const headers = { ...baseSecurityHeaders };
  return {
    plugins: [react(), devCsp()],
    resolve: {
      alias: { "@lab/api-client": fileURLToPath(new URL("../typescript/src/index.ts", import.meta.url)) },
    },
    server: { port: 5173, strictPort: true, headers, proxy },
    preview: { headers: { ...headers, "Content-Security-Policy": buildCsp({}), "Cache-Control": "no-store" }, proxy },
    build: { sourcemap: false, assetsInlineLimit: 0 },
    test: { environment: "jsdom", globals: true, setupFiles: ["./src/test/setup.ts"], include: ["src/**/*.test.{ts,tsx}"] },
  };
});

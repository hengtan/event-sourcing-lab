import react from "@vitejs/plugin-react";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { loadEnv, type Plugin } from "vite";
import { defineConfig } from "vitest/config";
import { localUrls } from "../typescript/src/index";
import { baseSecurityHeaders, buildCsp } from "./src/lib/security/csp";
import { originOf, resolveServiceUrls } from "./src/lib/security/urls";

const inlineScripts = /<script(?![^>]*\bsrc=)[^>]*>([\s\S]*?)<\/script>/gi;

function connectOrigins(mode: string): string[] {
  const urls = resolveServiceUrls(localUrls, loadEnv(mode, process.cwd(), "VITE_"));
  return [...new Set(Object.values(urls).map(originOf))];
}

function devCsp(origins: string[]): Plugin {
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
          res.setHeader("Content-Security-Policy", buildCsp({ connectOrigins: origins, development: true, scriptHashes: hashes }));
        }
        next();
      });
    },
  };
}

export default defineConfig(({ mode }) => {
  const origins = connectOrigins(mode);
  const headers = { ...baseSecurityHeaders };
  return {
    plugins: [react(), devCsp(origins)],
    resolve: {
      alias: { "@lab/api-client": fileURLToPath(new URL("../typescript/src/index.ts", import.meta.url)) },
    },
    server: { port: 5173, strictPort: true, headers },
    preview: { headers: { ...headers, "Content-Security-Policy": buildCsp({ connectOrigins: origins }), "Cache-Control": "no-store" } },
    build: { sourcemap: false, assetsInlineLimit: 0 },
    test: { environment: "jsdom", globals: true, setupFiles: ["./src/test/setup.ts"], include: ["src/**/*.test.{ts,tsx}"] },
  };
});

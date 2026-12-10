import { runtimeStyleHashes } from "./styleHashes";

export interface CspOptions {
  connectOrigins: readonly string[];
  development?: boolean;
  scriptHashes?: readonly string[];
  upgradeInsecureRequests?: boolean;
}

const DEV_SOCKETS = ["ws://localhost:5173", "ws://127.0.0.1:5173"];

export function buildCsp(options: CspOptions): string {
  const dev = options.development === true;
  const connect = ["'self'", ...options.connectOrigins, ...(dev ? DEV_SOCKETS : [])];
  const script = ["'self'", ...(options.scriptHashes ?? []).map((h) => `'${h}'`)];
  const style = dev ? ["'self'", "'unsafe-inline'"] : ["'self'", ...runtimeStyleHashes.map((h) => `'${h}'`)];
  const directives: [string, readonly string[]][] = [
    ["default-src", ["'self'"]],
    ["script-src", script],
    ["style-src", style],
    ["img-src", ["'self'", "data:"]],
    ["font-src", ["'self'"]],
    ["connect-src", connect],
    ["frame-src", ["'none'"]],
    ["worker-src", ["'none'"]],
    ["manifest-src", ["'self'"]],
    ["media-src", ["'none'"]],
    ["object-src", ["'none'"]],
    ["base-uri", ["'none'"]],
    ["form-action", ["'self'"]],
    ["frame-ancestors", ["'none'"]],
  ];
  const parts = directives.map(([name, values]) => `${name} ${[...new Set(values)].join(" ")}`);
  if (options.upgradeInsecureRequests) parts.push("upgrade-insecure-requests");
  return parts.join("; ");
}

export const baseSecurityHeaders: Readonly<Record<string, string>> = {
  "X-Content-Type-Options": "nosniff",
  "X-Frame-Options": "DENY",
  "Referrer-Policy": "no-referrer",
  "Permissions-Policy": "camera=(), microphone=(), geolocation=(), payment=(), usb=(), serial=(), bluetooth=(), interest-cohort=()",
  "Cross-Origin-Opener-Policy": "same-origin",
  "Cross-Origin-Resource-Policy": "same-origin",
  "X-Permitted-Cross-Domain-Policies": "none",
};

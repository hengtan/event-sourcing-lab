const LOOPBACK = new Set(["localhost", "127.0.0.1", "[::1]"]);

export function parseServiceUrl(raw: string, name: string): string {
  let url: URL;
  try {
    url = new URL(raw);
  } catch {
    throw new Error(`${name} is not a valid URL`);
  }
  const secure = url.protocol === "https:";
  const loopback = url.protocol === "http:" && LOOPBACK.has(url.hostname);
  if (!secure && !loopback) throw new Error(`${name} must be https, or http on loopback`);
  if (url.username || url.password) throw new Error(`${name} must not carry credentials`);
  if (url.search || url.hash) throw new Error(`${name} must not carry a query or fragment`);
  return url.origin + url.pathname.replace(/\/+$/, "");
}

export function safeHttpUrl(raw: string | undefined, fallback: string): string {
  if (!raw) return fallback;
  try {
    const url = new URL(raw);
    return url.protocol === "https:" || url.protocol === "http:" ? url.toString().replace(/\/+$/, "") : fallback;
  } catch {
    return fallback;
  }
}

export const originOf = (raw: string): string => new URL(raw).origin;

export function resolveServiceUrls<T extends object>(defaults: T, source: Record<string, unknown>): T {
  const resolved: Record<string, string> = { ...(defaults as Record<string, string>) };
  for (const name of Object.keys(defaults)) {
    const variable = `VITE_${name.toUpperCase()}_URL`;
    const raw = source[variable];
    if (typeof raw === "string" && raw !== "") resolved[name] = parseServiceUrl(raw, variable);
  }
  return resolved as T;
}

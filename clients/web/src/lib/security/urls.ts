export function safeHttpUrl(raw: string | undefined, fallback: string): string {
  if (!raw) return fallback;
  try {
    const url = new URL(raw);
    return url.protocol === "https:" || url.protocol === "http:" ? url.toString().replace(/\/+$/, "") : fallback;
  } catch {
    return fallback;
  }
}

const SAME_ORIGIN = "https://same-origin.invalid";

/**
 * Accepts an absolute http(s) address or a path on the console's own origin.
 * A value that names another scheme, or that a browser would resolve to another
 * host (two leading slashes, a backslash, a tab between the slashes), falls back.
 */
export function safeLinkUrl(raw: string | undefined, fallback: string): string {
  const value = raw?.trim();
  if (!value) return fallback;
  try {
    if (value.startsWith("/")) {
      if (value.includes("\\")) return fallback;
      const url = new URL(value, SAME_ORIGIN);
      return url.origin === SAME_ORIGIN ? `${url.pathname}${url.search}${url.hash}` : fallback;
    }
    const url = new URL(value);
    return url.protocol === "https:" || url.protocol === "http:" ? url.toString() : fallback;
  } catch {
    return fallback;
  }
}

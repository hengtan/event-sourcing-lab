export function safeHttpUrl(raw: string | undefined, fallback: string): string {
  if (!raw) return fallback;
  try {
    const url = new URL(raw);
    return url.protocol === "https:" || url.protocol === "http:" ? url.toString().replace(/\/+$/, "") : fallback;
  } catch {
    return fallback;
  }
}

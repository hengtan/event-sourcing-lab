import { isSafeSegment } from "./ids";

export interface StoredAccount {
  id: string;
  openedAt: string;
}

const LIMIT = 12;

export function sanitizeKnownAccounts(parsed: unknown): StoredAccount[] {
  if (!Array.isArray(parsed)) return [];
  const seen = new Set<string>();
  const clean: StoredAccount[] = [];
  for (const entry of parsed) {
    const id: unknown = (entry as { id?: unknown } | null)?.id;
    if (!isSafeSegment(id) || seen.has(id)) continue;
    const at: unknown = (entry as { openedAt?: unknown }).openedAt;
    const openedAt = typeof at === "string" && at.length <= 40 && !Number.isNaN(Date.parse(at)) ? at : new Date(0).toISOString();
    seen.add(id);
    clean.push({ id, openedAt });
    if (clean.length === LIMIT) break;
  }
  return clean;
}

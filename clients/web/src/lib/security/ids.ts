const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const SAFE_SEGMENT = /^[A-Za-z0-9._~-]{1,128}$/;
const SAFE_TOKEN = /^[\x21-\x7E]{1,4096}$/;
const SAFE_SUBJECT = /^[A-Za-z0-9._:-]{1,128}$/;

export const isUuid = (raw: unknown): raw is string => typeof raw === "string" && UUID.test(raw);

export const isSafeSegment = (raw: unknown): raw is string => typeof raw === "string" && SAFE_SEGMENT.test(raw) && raw !== "." && raw !== "..";

export const isSafeToken = (raw: unknown): raw is string => typeof raw === "string" && SAFE_TOKEN.test(raw);

export const isSafeSubject = (raw: unknown): raw is string => typeof raw === "string" && SAFE_SUBJECT.test(raw);

export const isPlainEmail = (raw: unknown): raw is string =>
  typeof raw === "string" && raw.length >= 3 && raw.length <= 254 && raw.includes("@") && !/[\u0000-\u001f\u007f]/.test(raw);

export function requireUuid(raw: unknown, what = "id"): string {
  if (!isUuid(raw)) throw new Error(`invalid ${what}`);
  return raw.toLowerCase();
}

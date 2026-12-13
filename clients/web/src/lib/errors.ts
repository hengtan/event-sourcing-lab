import { errorCode } from "@lab/api-client";
import { dictionary, getLocale, t, type Key } from "./i18n";

const throttled = {
  rate_limited: "error.rate_limited",
  tenant_quota_exceeded: "error.tenant_quota_exceeded",
  service_saturated: "error.service_saturated",
  tenant_quota_unavailable: "error.service_saturated",
} as const satisfies Record<string, Key>;

const DEFAULT_WAIT_SECONDS = 5;

export function retryAfterSeconds(error: unknown): number {
  const seconds = typeof error === "object" && error !== null ? (error as { retryAfterSeconds?: unknown }).retryAfterSeconds : undefined;
  return typeof seconds === "number" && Number.isFinite(seconds) && seconds >= 1 ? Math.ceil(seconds) : DEFAULT_WAIT_SECONDS;
}

export function messageFor(error: unknown): string {
  const code = errorCode(error);
  if (code && code in throttled) return t(throttled[code as keyof typeof throttled], { seconds: retryAfterSeconds(error) });
  const key = `error.${code}` as Key;
  if (code && key in dictionary[getLocale()]) return t(key);
  return t("common.fallback");
}

export const unreachableMessage = (): string => t("common.unreachable");

export const explain = (error: unknown): string => (error instanceof TypeError ? unreachableMessage() : messageFor(error));

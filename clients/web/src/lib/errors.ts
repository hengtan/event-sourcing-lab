import { errorCode } from "@lab/api-client";
import { dictionary, getLocale, t, type Key } from "./i18n";

export function messageFor(error: unknown): string {
  const code = errorCode(error);
  const key = `error.${code}` as Key;
  if (code && key in dictionary[getLocale()]) return t(key);
  return t("common.fallback");
}

export const unreachableMessage = (): string => t("common.unreachable");

export const explain = (error: unknown): string => (error instanceof TypeError ? unreachableMessage() : messageFor(error));

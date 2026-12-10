import { dictionary, getLocale, t, type Key } from "../../lib/i18n";

export interface Snapshot {
  accountId: string;
  balance: number;
  version: number;
  currency: string;
}

export interface Line {
  kind: string;
  amount: number;
  at: string;
  reference: string | null;
  merchant?: string | null;
}

export type Intent = "deposit" | "withdraw" | "card";

export const isSynced = (lines: readonly Line[], version: number): boolean => lines.length - 1 >= version;

export const labelFor = (kind: string): string => {
  const key = `kind.${kind}` as Key;
  return key in dictionary[getLocale()] ? t(key) : kind;
};

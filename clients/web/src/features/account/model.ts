import { dictionary, getLocale, t, type Key } from "../../lib/i18n";

export interface Snapshot {
  accountId: string;
  balance: number;
  version: number;
  currency: string;
}

export interface Line {
  id: string;
  kind: string;
  eventType: string;
  amount: number;
  at: string;
  reference: string | null;
  merchant?: string | null;
  counterpartyAccountId?: string | null;
  correlationId?: string | null;
  revision?: number | null;
}

export type Intent = "deposit" | "withdraw" | "card";

export const isSynced = (lines: readonly Line[], version: number): boolean => lines.length - 1 >= version;

export const kindOf = (line: { kind: string; reference?: string | null }): string => {
  const ref = line.reference ?? "";
  if (line.kind === "deposit" && ref.endsWith(":credit")) return "transfer-in";
  if (line.kind === "deposit" && ref.endsWith(":refund")) return "transfer-refund";
  return line.kind;
};

export const labelFor = (kind: string): string => {
  const key = `kind.${kind}` as Key;
  return key in dictionary[getLocale()] ? t(key) : kind;
};

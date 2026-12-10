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

export const kindLabel: Record<string, string> = {
  "account-opened": "Conta aberta",
  deposit: "Depósito",
  withdrawal: "Saque",
  "card-purchase": "Compra no cartão",
  "transfer-out": "Transferência enviada",
};

export const labelFor = (kind: string): string => kindLabel[kind] ?? kind;

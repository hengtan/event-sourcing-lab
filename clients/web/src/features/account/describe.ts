import { ArrowDownLeft, ArrowLeftRight, Banknote, Plus, Store, Undo2, type LucideIcon } from "lucide-react";
import { t } from "../../lib/i18n";
import { kindOf, labelFor, type Line } from "./model";
import { maskOf } from "./useAccounts";

export interface LineView {
  kind: string;
  title: string;
  subtitle?: string;
  icon: LucideIcon | undefined;
}

const icons: Record<string, LucideIcon> = {
  deposit: ArrowDownLeft,
  withdrawal: Banknote,
  "card-purchase": Store,
  "transfer-out": ArrowLeftRight,
  "transfer-in": ArrowLeftRight,
  "transfer-refund": Undo2,
  "account-opened": Plus,
};

export function describeLine(line: Line): LineView {
  return describeKind(kindOf(line), line.merchant, line.counterpartyAccountId ? maskOf(line.counterpartyAccountId) : undefined);
}

/** Names a movement from its kind, its merchant and the other account already masked, for a caller that holds nothing more. */
export function describeKind(kind: string, merchantName?: string | null, other?: string): LineView {
  const merchant = kind === "card-purchase" && merchantName ? merchantName : undefined;
  const party = other && kind === "transfer-out" ? t("line.to", { account: other }) : other && kind === "transfer-in" ? t("line.from", { account: other }) : undefined;
  return {
    kind,
    title: merchant ?? party ?? labelFor(kind),
    subtitle: merchant || party ? labelFor(kind) : undefined,
    icon: icons[kind],
  };
}

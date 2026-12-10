import { ArrowDownLeft, ArrowLeftRight, Banknote, Plus, Store, Undo2, type LucideIcon } from "lucide-react";
import { kindOf, labelFor, type Line } from "./model";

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
  const kind = kindOf(line);
  const merchant = kind === "card-purchase" && line.merchant ? line.merchant : undefined;
  return {
    kind,
    title: merchant ?? labelFor(kind),
    subtitle: merchant ? labelFor(kind) : undefined,
    icon: icons[kind],
  };
}

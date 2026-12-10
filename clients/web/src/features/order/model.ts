import { t, type Key } from "../../lib/i18n";

export interface OrderView {
  orderId: string;
  status: string;
  reason?: string | null;
  total: number;
}

export interface PaymentView {
  status: string;
  amount: number;
  reason?: string | null;
}

export interface FlagView {
  reason?: string | null;
  score?: number | null;
}

export interface InvoiceView {
  number: string;
  amount: number;
}

export interface NotificationView {
  kind: string;
  body: string;
  recipient?: string | null;
}

export interface Reactions {
  payment?: PaymentView;
  flag?: FlagView;
  invoice?: InvoiceView;
  notifications: NotificationView[];
}

export interface OrderSnapshot {
  order: OrderView;
  reactions: Reactions;
}

export const isFinal = (order: OrderView): boolean => order.status === "Completed" || order.status === "Cancelled";

export const isSettled = ({ order, reactions }: OrderSnapshot): boolean =>
  order.status === "Cancelled" ? reactions.notifications.length > 0 : order.status === "Completed" && !!reactions.invoice && reactions.notifications.length > 0;

const known = ["Completed", "Cancelled", "Paid"];

export const headline = (status: string): string => t(`order.head.${known.includes(status) ? status : "default"}` as Key);

export function reasonText(reason: string | null | undefined): string | undefined {
  if (!reason) return undefined;
  if (reason.startsWith("out_of_stock:")) return t("order.reason.stock", { sku: reason.slice("out_of_stock:".length) });
  if (reason.startsWith("payment_declined")) return t("order.reason.declined");
  return t("order.reason.default");
}

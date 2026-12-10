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

export function headline(status: string): string {
  switch (status) {
    case "Completed":
      return "Pedido concluído";
    case "Cancelled":
      return "Pedido cancelado";
    case "Paid":
      return "Pago, aguardando o resto";
    default:
      return "Pedido em andamento";
  }
}

export function reasonText(reason: string | null | undefined): string | undefined {
  if (!reason) return undefined;
  if (reason.startsWith("out_of_stock:")) return `Sem estoque de ${reason.slice("out_of_stock:".length)}. Nada foi cobrado.`;
  if (reason.startsWith("payment_declined")) return "O pagamento foi recusado. Nada foi cobrado.";
  return "O pedido foi cancelado. Nada foi cobrado.";
}

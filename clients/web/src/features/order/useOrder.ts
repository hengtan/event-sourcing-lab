import { useCallback } from "react";
import type { OrdersApi } from "../../lib/lab";
import { useWatch } from "../../lib/poll";
import { isSettled, type OrderSnapshot } from "./model";

export async function readOrder(api: OrdersApi, id: string): Promise<OrderSnapshot> {
  const path = { orderId: id };
  const [order, payment, flag, invoice, notifications] = await Promise.all([
    api.orders.GET("/orders/{id}", { params: { path: { id }, header: {} } }),
    api.payments.GET("/payments/{orderId}", { params: { path, header: {} } }),
    api.antifraud.GET("/flags/{orderId}", { params: { path, header: {} } }),
    api.invoices.GET("/invoices/{orderId}", { params: { path, header: {} } }),
    api.notifications.GET("/notifications/{orderId}", { params: { path, header: {} } }),
  ]);
  if (!order.data) throw order.error;
  return {
    order: order.data,
    reactions: { payment: payment.data, flag: flag.data, invoice: invoice.data, notifications: notifications.data ?? [] },
  };
}

export function useOrder(api: OrdersApi, id: string, wait?: (ms: number) => Promise<void>) {
  const read = useCallback(() => readOrder(api, id), [api, id]);
  return useWatch(read, isSettled, wait);
}

import { lazyScreen } from "./lib/lazyScreen";
import type { Route } from "./App";

export const AccountPicker = lazyScreen(() => import("./features/account/AccountPicker").then((m) => m.AccountPicker));
export const AccountScreen = lazyScreen(() => import("./features/account/AccountScreen").then((m) => m.AccountScreen));
export const TransferForm = lazyScreen(() => import("./features/transfer/TransferForm").then((m) => m.TransferForm));
export const TransferRun = lazyScreen(() => import("./features/transfer/TransferRun").then((m) => m.TransferRun));
export const OrderForm = lazyScreen(() => import("./features/order/OrderForm").then((m) => m.OrderForm));
export const OrderRun = lazyScreen(() => import("./features/order/OrderRun").then((m) => m.OrderRun));
export const StockScreen = lazyScreen(() => import("./features/stock/StockScreen").then((m) => m.StockScreen));
export const PrivacyScreen = lazyScreen(() => import("./features/privacy/PrivacyScreen").then((m) => m.PrivacyScreen));
export const WorkshopScreen = lazyScreen(() => import("./features/workshop/WorkshopScreen").then((m) => m.WorkshopScreen));
export const OperationsScreen = lazyScreen(() => import("./features/operations/OperationsScreen").then((m) => m.OperationsScreen));
export const SecurityScreen = lazyScreen(() => import("./features/auth/SecurityScreen").then((m) => m.SecurityScreen));
export const AnalyticsScreen = lazyScreen(() => import("./features/analytics/AnalyticsScreen").then((m) => m.AnalyticsScreen));

export type Screen = { preload(): Promise<void> };

const byPage: Record<Exclude<Route["page"], "account">, Screen> = {
  home: AccountPicker,
  transfers: TransferForm,
  orders: OrderForm,
  stock: StockScreen,
  privacy: PrivacyScreen,
  workshop: WorkshopScreen,
  operations: OperationsScreen,
  security: SecurityScreen,
  analytics: AnalyticsScreen,
};

export function screenOf(route: Route): Screen {
  if (route.page === "account") return AccountScreen;
  if (route.page === "transfers" && route.id) return TransferRun;
  if (route.page === "orders" && route.id) return OrderRun;
  return byPage[route.page];
}

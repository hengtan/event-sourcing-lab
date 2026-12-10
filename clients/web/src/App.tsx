import { useEffect, useRef, useState } from "react";
import { AccountPicker } from "./features/account/AccountPicker";
import { AccountScreen } from "./features/account/AccountScreen";
import { CommandBar } from "./features/command/CommandBar";
import { OrderForm } from "./features/order/OrderForm";
import { PrivacyScreen } from "./features/privacy/PrivacyScreen";
import { StockScreen } from "./features/stock/StockScreen";
import { WorkshopScreen } from "./features/workshop/WorkshopScreen";
import { OrderRun } from "./features/order/OrderRun";
import { TransferForm } from "./features/transfer/TransferForm";
import { TransferRun } from "./features/transfer/TransferRun";
import { lab, jaegerUrl, type LabApi } from "./lib/lab";
import { isAccountId } from "./lib/money";
import { forgetAccount, knownAccounts, rememberAccount, rememberOrder } from "./lib/storage";

export type Route = { page: "home" } | { page: "stock" } | { page: "privacy" } | { page: "workshop" } | { page: "account"; id: string } | { page: "transfers"; id?: string } | { page: "orders"; id?: string };

export function parseRoute(hash: string): Route {
  const match = /^#\/(accounts|transfers|orders|stock|privacy|workshop)(?:\/([^/]+))?$/.exec(hash);
  const id = match?.[2] && isAccountId(match[2]) ? match[2].toLowerCase() : undefined;
  if (match?.[1] === "accounts" && id) return { page: "account", id };
  if (match?.[1] === "transfers") return { page: "transfers", id };
  if (match?.[1] === "orders") return { page: "orders", id };
  if (match?.[1] === "stock") return { page: "stock" };
  if (match?.[1] === "privacy") return { page: "privacy" };
  if (match?.[1] === "workshop") return { page: "workshop" };
  return { page: "home" };
}

const titles: Record<Route["page"], string> = {
  home: "Contas",
  account: "Conta",
  transfers: "Transferência",
  orders: "Pedido",
  stock: "Estoque",
  privacy: "Privacidade",
  workshop: "Oficina",
};

const go = (hash: string) => {
  window.location.hash = hash.replace(/^#/, "");
};

export function App({ api = lab }: { api?: LabApi }) {
  const [route, setRoute] = useState(() => parseRoute(window.location.hash));
  const [known, setKnown] = useState(() => knownAccounts());

  useEffect(() => {
    const onHash = () => setRoute(parseRoute(window.location.hash));
    window.addEventListener("hashchange", onHash);
    return () => window.removeEventListener("hashchange", onHash);
  }, []);

  const open = (next: string) => {
    setKnown(rememberAccount(next));
    go(`/accounts/${next}`);
  };

  const main = useRef<HTMLElement>(null);
  const shown = useRef(`${route.page}:${"id" in route ? (route.id ?? "") : ""}`);
  const where = `${route.page}:${"id" in route ? (route.id ?? "") : ""}`;

  useEffect(() => {
    document.title = `${titles[route.page]} · Console do Lab`;
    if (shown.current === where) return;
    shown.current = where;
    const heading = main.current?.querySelector("h1");
    heading?.setAttribute("tabindex", "-1");
    heading?.focus();
  }, [where]);

  const current = (page: Route["page"]) => (route.page === page || (page === "home" && route.page === "account") ? "page" : undefined);

  return (
    <>
      <button className="skip" type="button" onClick={() => main.current?.focus()}>Pular para o conteúdo</button>
      <nav className="bar" aria-label="Principal">
        <strong>Console do Lab</strong>
        <div className="links">
          <a href="#/" aria-current={current("home")}>Contas</a>
          <a href="#/transfers" aria-current={current("transfers")}>Transferências</a>
          <a href="#/orders" aria-current={current("orders")}>Pedidos</a>
          <a href="#/stock" aria-current={current("stock")}>Estoque</a>
          <a href="#/privacy" aria-current={current("privacy")}>Privacidade</a>
          <a href="#/workshop" aria-current={current("workshop")}>Oficina</a>
          <a href={jaegerUrl} target="_blank" rel="noopener noreferrer">Rastros</a>
          <CommandBar api={api} navigate={go} />
        </div>
      </nav>
      <main ref={main} tabIndex={-1} style={{ outline: "none" }}>
        {route.page === "account" && <AccountScreen api={api} id={route.id} />}
        {route.page === "home" && <AccountPicker api={api} known={known} onOpen={open} onForget={(x) => setKnown(forgetAccount(x))} />}
        {route.page === "transfers" && (route.id ? <TransferRun api={api} id={route.id} /> : <TransferForm api={api} known={known} onStarted={(id) => go(`/transfers/${id}`)} />)}
        {route.page === "orders" && (route.id ? <OrderRun api={api} id={route.id} /> : <OrderForm api={api} onStarted={(id) => { rememberOrder(id); go(`/orders/${id}`); }} />)}
        {route.page === "stock" && <StockScreen api={api} />}
        {route.page === "privacy" && <PrivacyScreen api={api} />}
        {route.page === "workshop" && <WorkshopScreen api={api} />}
      </main>
    </>
  );
}

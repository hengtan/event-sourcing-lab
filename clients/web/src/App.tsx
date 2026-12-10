import { useEffect, useState } from "react";
import { AccountPicker } from "./features/account/AccountPicker";
import { AccountScreen } from "./features/account/AccountScreen";
import { CommandBar } from "./features/command/CommandBar";
import { OrderForm } from "./features/order/OrderForm";
import { OrderRun } from "./features/order/OrderRun";
import { TransferForm } from "./features/transfer/TransferForm";
import { TransferRun } from "./features/transfer/TransferRun";
import { lab, type LabApi } from "./lib/lab";
import { isAccountId } from "./lib/money";
import { forgetAccount, knownAccounts, rememberAccount } from "./lib/storage";

export type Route = { page: "home" } | { page: "account"; id: string } | { page: "transfers"; id?: string } | { page: "orders"; id?: string };

export function parseRoute(hash: string): Route {
  const match = /^#\/(accounts|transfers|orders)(?:\/([^/]+))?$/.exec(hash);
  const id = match?.[2] && isAccountId(match[2]) ? match[2].toLowerCase() : undefined;
  if (match?.[1] === "accounts" && id) return { page: "account", id };
  if (match?.[1] === "transfers") return { page: "transfers", id };
  if (match?.[1] === "orders") return { page: "orders", id };
  return { page: "home" };
}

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

  const current = (page: Route["page"]) => (route.page === page || (page === "home" && route.page === "account") ? "page" : undefined);

  return (
    <>
      <nav className="bar" aria-label="Principal">
        <strong>Console do Lab</strong>
        <div className="links">
          <a href="#/" aria-current={current("home")}>Contas</a>
          <a href="#/transfers" aria-current={current("transfers")}>Transferências</a>
          <a href="#/orders" aria-current={current("orders")}>Pedidos</a>
          <CommandBar api={api} navigate={go} />
        </div>
      </nav>
      <main>
        {route.page === "account" && <AccountScreen api={api} id={route.id} />}
        {route.page === "home" && <AccountPicker api={api} known={known} onOpen={open} onForget={(x) => setKnown(forgetAccount(x))} />}
        {route.page === "transfers" && (route.id ? <TransferRun api={api} id={route.id} /> : <TransferForm api={api} known={known} onStarted={(id) => go(`/transfers/${id}`)} />)}
        {route.page === "orders" && (route.id ? <OrderRun api={api} id={route.id} /> : <OrderForm api={api} onStarted={(id) => go(`/orders/${id}`)} />)}
      </main>
    </>
  );
}

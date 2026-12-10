import { useEffect, useRef, useState } from "react";
import { Icon, Mark } from "./components/Icon";
import { SecurityScreen } from "./features/auth/SecurityScreen";
import { SignInScreen } from "./features/auth/SignInScreen";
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
import { endSession, useSession } from "./lib/session";
import { forgetAccount, knownAccounts, rememberAccount, rememberOrder } from "./lib/storage";

export type Route = { page: "home" } | { page: "stock" } | { page: "privacy" } | { page: "workshop" } | { page: "security" } | { page: "account"; id: string } | { page: "transfers"; id?: string } | { page: "orders"; id?: string };

export function parseRoute(hash: string): Route {
  const match = /^#\/(accounts|transfers|orders|stock|privacy|workshop|security)(?:\/([^/]+))?$/.exec(hash);
  const id = match?.[2] && isAccountId(match[2]) ? match[2].toLowerCase() : undefined;
  if (match?.[1] === "accounts" && id) return { page: "account", id };
  if (match?.[1] === "transfers") return { page: "transfers", id };
  if (match?.[1] === "orders") return { page: "orders", id };
  if (match?.[1] === "stock") return { page: "stock" };
  if (match?.[1] === "privacy") return { page: "privacy" };
  if (match?.[1] === "workshop") return { page: "workshop" };
  if (match?.[1] === "security") return { page: "security" };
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
  security: "Segurança",
};

const go = (hash: string) => {
  window.location.hash = hash.replace(/^#/, "");
};

export function App({ api = lab }: { api?: LabApi }) {
  const session = useSession();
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

  const [wasSignedIn, setWasSignedIn] = useState(false);
  useEffect(() => {
    if (session) setWasSignedIn(true);
  }, [session]);

  const current = (page: Route["page"]) => (route.page === page || (page === "home" && route.page === "account") ? "page" : undefined);

  if (!session) {
    return (
      <>
        <button className="skip" type="button" onClick={() => main.current?.focus()}>Pular para o conteúdo</button>
        <main ref={main} className="bare" tabIndex={-1} style={{ outline: "none" }}>
          <SignInScreen api={api} expired={wasSignedIn} />
        </main>
      </>
    );
  }

  const initials = session.email.slice(0, 2).toUpperCase();

  return (
    <>
      <button className="skip" type="button" onClick={() => main.current?.focus()}>Pular para o conteúdo</button>
      <div className="shell">
        <nav className="side" aria-label="Principal">
          <div className="brand"><span className="mark"><Mark /></span><span>Console do Lab</span></div>
          <CommandBar api={api} navigate={go} />
          <div className="nav-group">
            <span className="nav-label" aria-hidden="true">Dinheiro</span>
            <a href="#/" aria-current={current("home")}><Icon name="accounts" />Contas</a>
            <a href="#/transfers" aria-current={current("transfers")}><Icon name="transfer" />Transferências</a>
          </div>
          <div className="nav-group">
            <span className="nav-label" aria-hidden="true">Comércio</span>
            <a href="#/orders" aria-current={current("orders")}><Icon name="orders" />Pedidos</a>
            <a href="#/stock" aria-current={current("stock")}><Icon name="stock" />Estoque</a>
          </div>
          <div className="nav-group">
            <span className="nav-label" aria-hidden="true">Sistema</span>
            <a href="#/privacy" aria-current={current("privacy")}><Icon name="privacy" />Privacidade</a>
            <a href="#/workshop" aria-current={current("workshop")}><Icon name="workshop" />Oficina</a>
            <a href="#/security" aria-current={current("security")}><Icon name="security" />Segurança</a>
            <a href={jaegerUrl} target="_blank" rel="noopener noreferrer"><Icon name="traces" />Rastros</a>
          </div>
          <div className="me">
            <span className="avatar" aria-hidden="true">{initials}</span>
            <span className="me-text">
              <span className="me-email">{session.email}</span>
              <button className="link" type="button" onClick={() => endSession()} aria-label={`Sair de ${session.email}`}>Sair</button>
            </span>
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
        {route.page === "security" && <SecurityScreen api={api} />}
      </main>
      </div>
    </>
  );
}

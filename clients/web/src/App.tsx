import { Fragment, useEffect, useRef, useState } from "react";
import { brand } from "./brand";
import { ConfirmEmailScreen } from "./features/auth/ConfirmEmailScreen";
import { SecurityScreen } from "./features/auth/SecurityScreen";
import { SignInScreen } from "./features/auth/SignInScreen";
import { AccountPicker } from "./features/account/AccountPicker";
import { AccountScreen } from "./features/account/AccountScreen";
import { AnalyticsScreen } from "./features/analytics/AnalyticsScreen";
import { isTenantAdmin } from "./features/analytics/model";
import { CommandBar } from "./features/command/CommandBar";
import { OrderForm } from "./features/order/OrderForm";
import { OperationsScreen } from "./features/operations/OperationsScreen";
import { PrivacyScreen } from "./features/privacy/PrivacyScreen";
import { StockScreen } from "./features/stock/StockScreen";
import { WorkshopScreen } from "./features/workshop/WorkshopScreen";
import { OrderRun } from "./features/order/OrderRun";
import { TransferForm } from "./features/transfer/TransferForm";
import { TransferRun } from "./features/transfer/TransferRun";
import { AppShell } from "./layout/AppShell";
import type { Crumb } from "./layout/Topbar";
import { claimsOf, isStaff, setEngineeringShown, useEngineeringShown } from "./lib/claims";
import { t, useLocale, type Key } from "./lib/i18n";
import { lab, labStreams, type LabApi, type LabStreams } from "./lib/lab";
import { isAccountId } from "./lib/money";
import { endSession, useSession, useSessionReady } from "./lib/session";
import { forgetAccount, knownAccounts, rememberAccount, rememberOrder } from "./lib/storage";

export type Route = { page: "home" } | { page: "stock" } | { page: "privacy" } | { page: "workshop" } | { page: "operations" } | { page: "analytics" } | { page: "security" } | { page: "account"; id: string } | { page: "transfers"; id?: string; from?: string } | { page: "orders"; id?: string };

export function parseRoute(hash: string): Route {
  const [path = "", query = ""] = hash.split("?");
  const match = /^#\/(accounts|transfers|orders|stock|privacy|workshop|security|operations|analytics)(?:\/([^/]+))?$/.exec(path);
  const fromParam = new URLSearchParams(query).get("from") ?? "";
  const id = match?.[2] && isAccountId(match[2]) ? match[2].toLowerCase() : undefined;
  if (match?.[1] === "accounts" && id) return { page: "account", id };
  if (match?.[1] === "transfers") return { page: "transfers", id, from: isAccountId(fromParam) ? fromParam.toLowerCase() : undefined };
  if (match?.[1] === "orders") return { page: "orders", id };
  if (match?.[1] === "stock") return { page: "stock" };
  if (match?.[1] === "privacy") return { page: "privacy" };
  if (match?.[1] === "workshop") return { page: "workshop" };
  if (match?.[1] === "operations") return { page: "operations" };
  if (match?.[1] === "analytics") return { page: "analytics" };
  if (match?.[1] === "security") return { page: "security" };
  return { page: "home" };
}

const CONFIRM_ROUTE = "#/confirm-email";

export function confirmTokenFrom(hash: string): string | undefined {
  const [path = "", query = ""] = hash.split("?");
  if (path !== CONFIRM_ROUTE) return undefined;
  const token = new URLSearchParams(query).get("token") ?? "";
  return /^[A-Za-z0-9_-]{1,256}$/.test(token) ? token : "";
}

const scrubHash = () => window.history.replaceState(null, "", window.location.pathname + window.location.search);

const titles: Record<Route["page"], Key> = {
  home: "page.home",
  account: "page.account",
  transfers: "page.transfers",
  orders: "page.orders",
  stock: "page.stock",
  privacy: "page.privacy",
  workshop: "page.workshop",
  operations: "page.operations",
  analytics: "page.analytics",
  security: "page.security",
};

async function signOut(api: LabApi): Promise<void> {
  try {
    await api.bff?.DELETE("/bff/session");
  } catch {
    return endSession();
  }
  endSession();
}

const go = (hash: string) => {
  window.location.hash = hash.replace(/^#/, "");
};

const mask = (id: string): string => `•••• ${id.slice(-4)}`;

function crumbsOf(route: Route): Crumb[] {
  const own = { label: t(titles[route.page]) };
  if (route.page === "account") return [{ label: t("page.home"), href: "#/" }, { label: mask(route.id) }];
  if (route.page === "transfers" && route.id) return [{ label: t("nav.transfers"), href: "#/transfers" }, own];
  if (route.page === "orders" && route.id) return [{ label: t("nav.orders"), href: "#/orders" }, own];
  if (route.page === "transfers") return [{ label: t("nav.transfers") }];
  if (route.page === "orders") return [{ label: t("nav.orders") }];
  return [own];
}

export function App({ api = lab, streams = api === lab ? labStreams : undefined }: { api?: LabApi; streams?: LabStreams }) {
  const session = useSession();
  const ready = useSessionReady();
  const locale = useLocale();
  const engineering = useEngineeringShown();
  const [route, setRoute] = useState(() => parseRoute(window.location.hash));
  const [confirming, setConfirming] = useState(() => confirmTokenFrom(window.location.hash));
  const [known, setKnown] = useState(() => knownAccounts());

  useEffect(() => {
    const onHash = () => {
      const token = confirmTokenFrom(window.location.hash);
      if (token !== undefined) {
        setConfirming(token);
        scrubHash();
      }
      setRoute(parseRoute(window.location.hash));
    };
    window.addEventListener("hashchange", onHash);
    return () => window.removeEventListener("hashchange", onHash);
  }, []);

  useEffect(() => {
    if (confirming !== undefined) scrubHash();
  }, [confirming]);

  const open = (next: string) => {
    setKnown(rememberAccount(next));
    go(`/accounts/${next}`);
  };

  const main = useRef<HTMLElement>(null);
  const where = `${route.page}:${"id" in route ? (route.id ?? "") : ""}`;
  const shown = useRef(where);

  useEffect(() => {
    document.title = `${t(titles[route.page])} · ${brand.name}`;
    if (shown.current === where) return;
    shown.current = where;
    const heading = main.current?.querySelector("h1");
    heading?.setAttribute("tabindex", "-1");
    heading?.focus();
  }, [where, locale]);

  const skip = <button className="skip" type="button" onClick={() => main.current?.focus()}>{t("common.skip")}</button>;

  if (confirming !== undefined) {
    return (
      <Fragment key={locale}>
        {skip}
        <main ref={main} className="main-bare" tabIndex={-1} style={{ outline: "none" }}>
          <ConfirmEmailScreen key={confirming} api={api} token={confirming} onDone={() => { setConfirming(undefined); go("/"); }} />
        </main>
      </Fragment>
    );
  }

  if (!session && !ready && api === lab) return <div className="boot" role="status" aria-live="polite" aria-label={t("common.wait")} />;

  if (!session) {
    return (
      <Fragment key={locale}>
        {skip}
        <main ref={main} className="main-bare" tabIndex={-1} style={{ outline: "none" }}>
          <SignInScreen api={api} />
        </main>
      </Fragment>
    );
  }

  const staff = isStaff(claimsOf(session));
  const admin = isTenantAdmin(claimsOf(session));
  const forget = (x: string) => setKnown(forgetAccount(x));

  return (
    <Fragment key={locale}>
      <AppShell
        current={route.page === "account" ? "home" : route.page}
        crumbs={crumbsOf(route)}
        staff={staff}
        admin={admin}
        details={engineering || staff}
        engineeringOn={engineering}
        onEngineering={setEngineeringShown}
        email={session.email}
        onSignOut={() => void signOut(api)}
        search={<CommandBar api={api} navigate={go} />}
        main={main}
        skip={skip}
      >
        {route.page === "account" && <AccountScreen api={api} id={route.id} streams={streams} />}
        {route.page === "home" && <AccountPicker api={api} known={known} onOpen={open} onForget={forget} />}
        {route.page === "transfers" && (route.id ? <TransferRun api={api} id={route.id} streams={streams} /> : <TransferForm api={api} known={known} from={route.from} onStarted={(id) => go(`/transfers/${id}`)} />)}
        {route.page === "orders" && (route.id ? <OrderRun api={api} id={route.id} /> : <OrderForm api={api} onStarted={(id) => { rememberOrder(id); go(`/orders/${id}`); }} />)}
        {route.page === "stock" && <StockScreen api={api} />}
        {route.page === "privacy" && <PrivacyScreen api={api} />}
        {route.page === "workshop" && <WorkshopScreen api={api} />}
        {route.page === "operations" && <OperationsScreen api={api} staff={staff} me={session.email} />}
        {route.page === "security" && <SecurityScreen api={api} />}
        {route.page === "analytics" && <AnalyticsScreen api={api} tenantAdmin={admin} />}
      </AppShell>
    </Fragment>
  );
}

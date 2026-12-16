import { Fragment, useCallback, useEffect, useRef, useState } from "react";
import { brand } from "./brand";
import { ConfirmEmailScreen } from "./features/auth/ConfirmEmailScreen";
import { SignInScreen } from "./features/auth/SignInScreen";
import { isTenantAdmin } from "./features/analytics/model";
import { CommandBar } from "./features/command/CommandBar";
import { AppShell } from "./layout/AppShell";
import { ScreenFrame } from "./layout/ScreenFrame";
import type { Crumb } from "./layout/Topbar";
import { claimsOf, isStaff, setEngineeringShown, useEngineeringShown } from "./lib/claims";
import { t, useLocale, type Key } from "./lib/i18n";
import { lab, labStreams, type LabApi, type LabStreams } from "./lib/lab";
import { isAccountId } from "./lib/money";
import { endSession, useSession, useSessionReady } from "./lib/session";
import { forgetAccount, knownAccounts, rememberAccount, rememberOrder } from "./lib/storage";
import { AccountPicker, AccountScreen, AnalyticsScreen, OperationsScreen, OrderForm, OrderRun, PrivacyScreen, SecurityScreen, StockScreen, TransferForm, TransferRun, WorkshopScreen, screenOf, type Screen } from "./screens";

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

/**
 * The screen a signed-in page load is about to show, whose code is worth having before the console renders, or nothing on the
 * e-mail confirmation link, which has a page of its own whatever the session.
 */
export function screenAtBoot(hash: string): Screen | undefined {
  if (confirmTokenFrom(hash) !== undefined) return undefined;
  return screenOf(parseRoute(hash));
}

const placeOf = (route: Route): string => `${route.page}:${"id" in route ? (route.id ?? "") : ""}`;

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
  const [{ route, visit }, setPlace] = useState(() => ({ route: parseRoute(window.location.hash), visit: 0 }));
  const [confirming, setConfirming] = useState(() => confirmTokenFrom(window.location.hash));
  const [known, setKnown] = useState(() => knownAccounts());

  useEffect(() => {
    const onHash = () => {
      const token = confirmTokenFrom(window.location.hash);
      if (token !== undefined) {
        setConfirming(token);
        scrubHash();
      }
      const next = parseRoute(window.location.hash);
      setPlace((now) => ({ route: next, visit: placeOf(next) === placeOf(now.route) ? now.visit : now.visit + 1 }));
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
  const where = `${visit}:${placeOf(route)}`;
  const shown = useRef(where);

  const arrive = useCallback((at: string) => {
    if (shown.current === at) return;
    shown.current = at;
    const heading = main.current?.querySelector("h1");
    heading?.setAttribute("tabindex", "-1");
    heading?.focus();
  }, []);

  const framed = confirming === undefined && session !== undefined;

  useEffect(() => {
    document.title = `${t(titles[route.page])} · ${brand.name}`;
    if (!framed) arrive(where);
  }, [where, locale, framed, arrive]);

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
        <ScreenFrame title={t(titles[route.page])} where={where} onShown={arrive}>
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
        </ScreenFrame>
      </AppShell>
    </Fragment>
  );
}

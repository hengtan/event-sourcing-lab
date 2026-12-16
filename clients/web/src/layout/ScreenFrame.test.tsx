import { act, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { Component, type ComponentType, type ReactNode } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { App, parseRoute, screenAtBoot } from "../App";
import { endSession, startSession } from "../lib/session";
import { lazyScreen, ScreenLoadError } from "../lib/lazyScreen";
import * as screens from "../screens";
import { fakeLab } from "../test/fakeFlows";
import { profile } from "../test/sessions";
import { ScreenFrame } from "./ScreenFrame";

function deferred<P extends object>() {
  let settle!: { resolve: (c: ComponentType<P>) => void; reject: (e: unknown) => void };
  const load = vi.fn(() => new Promise<ComponentType<P>>((resolve, reject) => (settle = { resolve, reject })));
  return { load, settle: () => settle };
}

const Stock = ({ label }: { label: string }) => <h1>{label}</h1>;

class Outer extends Component<{ children: ReactNode }, { error?: string }> {
  override state: { error?: string } = {};
  static getDerivedStateFromError(error: Error) {
    return { error: error.message };
  }
  override render() {
    return this.state.error ? <p>outer caught {this.state.error}</p> : this.props.children;
  }
}

describe("a screen loaded on demand", () => {
  it("shows a loading status until its code arrives, then the screen, and only then reports it as shown", async () => {
    const { load, settle } = deferred<{ label: string }>();
    const Lazy = lazyScreen(load);
    const shown = vi.fn();
    render(<ScreenFrame title="Estoque" where="stock:" onShown={shown}><Lazy label="Estoque" /></ScreenFrame>);

    expect(screen.getByRole("status")).toHaveTextContent("Carregando");
    expect(screen.queryByRole("heading")).toBeNull();
    expect(shown).not.toHaveBeenCalled();

    await act(async () => settle().resolve(Stock));

    expect(screen.getByRole("heading", { level: 1, name: "Estoque" })).toBeInTheDocument();
    expect(screen.queryByRole("status")).toBeNull();
    expect(shown).toHaveBeenCalledWith("stock:");
    expect(load).toHaveBeenCalledTimes(1);
  });

  it("renders at once, without a loading status, when its code was preloaded before the first render, and fetches it once", async () => {
    const { load, settle } = deferred<{ label: string }>();
    const Lazy = lazyScreen(load);
    const preloading = Promise.all([Lazy.preload(), Lazy.preload()]);
    settle().resolve(Stock);
    await preloading;

    render(<ScreenFrame title="Estoque" where="stock:" onShown={() => undefined}><Lazy label="Estoque" /></ScreenFrame>);

    expect(screen.getByRole("heading", { level: 1, name: "Estoque" })).toBeInTheDocument();
    expect(screen.queryByRole("status")).toBeNull();
    expect(load).toHaveBeenCalledTimes(1);
  });

  it("keeps the page title as the heading and offers a reload when the code cannot be fetched", async () => {
    const { load, settle } = deferred<{ label: string }>();
    const Lazy = lazyScreen(load);
    const reload = vi.fn();
    const silence = vi.spyOn(console, "error").mockImplementation(() => undefined);
    render(<ScreenFrame title="Estoque" where="stock:" onShown={() => undefined} reload={reload}><Lazy label="Estoque" /></ScreenFrame>);

    await act(async () => settle().reject(new TypeError("Failed to fetch dynamically imported module")));

    expect(screen.getByRole("heading", { level: 1, name: "Estoque" })).toBeInTheDocument();
    expect(screen.getByRole("alert")).toHaveTextContent("Esta tela não carregou");
    await userEvent.click(screen.getByRole("button", { name: "Recarregar a página" }));
    expect(reload).toHaveBeenCalledTimes(1);
    silence.mockRestore();
  });

  it("preloading a screen whose code fails does not throw, and rendering it later asks for the code again instead of showing the reload", async () => {
    const load = vi.fn<() => Promise<ComponentType<{ label: string }>>>().mockRejectedValueOnce(new TypeError("offline")).mockResolvedValue(Stock);
    const Lazy = lazyScreen(load);
    await expect(Lazy.preload()).resolves.toBeUndefined();

    render(<ScreenFrame title="Estoque" where="stock:" onShown={() => undefined}><Lazy label="Estoque" /></ScreenFrame>);

    expect(await screen.findByRole("heading", { level: 1, name: "Estoque" })).toBeInTheDocument();
    expect(screen.queryByRole("alert")).toBeNull();
    expect(load).toHaveBeenCalledTimes(2);
  });

  it("tries a failed preload again on the next preload, and then renders the screen at once", async () => {
    const load = vi.fn<() => Promise<ComponentType<{ label: string }>>>().mockRejectedValueOnce(new TypeError("offline")).mockResolvedValue(Stock);
    const Lazy = lazyScreen(load);
    await Lazy.preload();
    await Lazy.preload();

    render(<ScreenFrame title="Estoque" where="stock:" onShown={() => undefined}><Lazy label="Estoque" /></ScreenFrame>);

    expect(screen.getByRole("heading", { level: 1, name: "Estoque" })).toBeInTheDocument();
    expect(screen.queryByRole("status")).toBeNull();
    expect(load).toHaveBeenCalledTimes(2);
  });

  it("reports the page that says the code failed as shown, so focus can move to its heading", async () => {
    const { load, settle } = deferred<{ label: string }>();
    const Lazy = lazyScreen(load);
    const shown = vi.fn();
    const silence = vi.spyOn(console, "error").mockImplementation(() => undefined);
    render(<ScreenFrame title="Estoque" where="2:stock:" onShown={shown}><Lazy label="Estoque" /></ScreenFrame>);
    expect(shown).not.toHaveBeenCalled();

    await act(async () => settle().reject(new TypeError("Failed to fetch dynamically imported module")));

    expect(screen.getByRole("alert")).toBeInTheDocument();
    expect(shown).toHaveBeenCalledWith("2:stock:");
    silence.mockRestore();
  });

  it("lets any other error go up to the boundary above, as before the split", () => {
    const Broken = () => {
      throw new Error("render bug");
    };
    const silence = vi.spyOn(console, "error").mockImplementation(() => undefined);

    render(<Outer><ScreenFrame title="Estoque" where="stock:" onShown={() => undefined}><Broken /></ScreenFrame></Outer>);

    expect(screen.getByText("outer caught render bug")).toBeInTheDocument();
    expect(screen.queryByRole("alert")).toBeNull();
    silence.mockRestore();
  });

  it("clears the failure when the route moves on", async () => {
    const Lazy = lazyScreen<{ label: string }>(() => Promise.reject(new ScreenLoadError("gone")));
    const silence = vi.spyOn(console, "error").mockImplementation(() => undefined);
    const view = render(<ScreenFrame title="Estoque" where="stock:" onShown={() => undefined}><Lazy label="Estoque" /></ScreenFrame>);
    await screen.findByRole("alert");

    view.rerender(<ScreenFrame title="Oficina" where="workshop:" onShown={() => undefined}><Stock label="Oficina" /></ScreenFrame>);

    expect(screen.getByRole("heading", { level: 1, name: "Oficina" })).toBeInTheDocument();
    expect(screen.queryByRole("alert")).toBeNull();
    silence.mockRestore();
  });
});

describe("the console routes", () => {
  afterEach(() => {
    endSession();
    window.history.replaceState(null, "", "/");
  });

  it("preloads, at boot, the screen each route renders", () => {
    const id = "6f1c2b3a-0d4e-4f5a-8b6c-7d8e9f0a1b2c";
    expect(screens.screenOf(parseRoute(""))).toBe(screens.AccountPicker);
    expect(screens.screenOf(parseRoute(`#/accounts/${id}`))).toBe(screens.AccountScreen);
    expect(screens.screenOf(parseRoute("#/transfers"))).toBe(screens.TransferForm);
    expect(screens.screenOf(parseRoute(`#/transfers/${id}`))).toBe(screens.TransferRun);
    expect(screens.screenOf(parseRoute("#/orders"))).toBe(screens.OrderForm);
    expect(screens.screenOf(parseRoute(`#/orders/${id}`))).toBe(screens.OrderRun);
    expect(screens.screenOf(parseRoute("#/stock"))).toBe(screens.StockScreen);
    expect(screens.screenOf(parseRoute("#/privacy"))).toBe(screens.PrivacyScreen);
    expect(screens.screenOf(parseRoute("#/workshop"))).toBe(screens.WorkshopScreen);
    expect(screens.screenOf(parseRoute("#/operations"))).toBe(screens.OperationsScreen);
    expect(screens.screenOf(parseRoute("#/security"))).toBe(screens.SecurityScreen);
    expect(screens.screenOf(parseRoute("#/analytics"))).toBe(screens.AnalyticsScreen);
  });

  it("warms, for a signed-in page load, the screen of the route, and nothing for the e-mail confirmation link", () => {
    const id = "6f1c2b3a-0d4e-4f5a-8b6c-7d8e9f0a1b2c";
    expect(screenAtBoot("#/confirm-email?token=abc")).toBeUndefined();
    expect(screenAtBoot("#/confirm-email")).toBeUndefined();
    expect(screenAtBoot("")).toBe(screens.AccountPicker);
    expect(screenAtBoot(`#/accounts/${id}`)).toBe(screens.AccountScreen);
    expect(screenAtBoot("#/workshop")).toBe(screens.WorkshopScreen);
  });

  it("starts fetching a screen when the pointer rests on its menu link or the keyboard reaches it, before the click", async () => {
    const stock = vi.spyOn(screens.StockScreen, "preload").mockResolvedValue(undefined);
    const workshop = vi.spyOn(screens.WorkshopScreen, "preload").mockResolvedValue(undefined);
    startSession(profile({ roles: ["operator"], customerId: "00000000-0000-4000-8000-000000000001" }));
    render(<App api={fakeLab({ account: true })} />);
    const nav = screen.getByRole("navigation", { name: "Principal" });

    await userEvent.hover(within(nav).getByRole("link", { name: /Estoque/ }));
    expect(stock).toHaveBeenCalled();
    expect(workshop).not.toHaveBeenCalled();
    within(nav).getByRole("link", { name: /Oficina/ }).focus();
    expect(workshop).toHaveBeenCalled();
    expect(window.location.hash).toBe("");
    stock.mockRestore();
    workshop.mockRestore();
  });

  it("moves focus to the heading of a screen whose code arrives after the route changed", async () => {
    startSession(profile({ customerId: "00000000-0000-4000-8000-000000000001" }));
    render(<App api={fakeLab({ account: true })} />);
    await screen.findByRole("heading", { level: 1, name: "Suas contas" });

    act(() => {
      window.location.hash = "#/workshop";
    });

    const heading = await screen.findByRole("heading", { level: 1, name: "A leitura é reconstruível?" });
    await waitFor(() => expect(heading).toHaveFocus());
    expect(document.title).toBe("Oficina · Meridian");
  });
});

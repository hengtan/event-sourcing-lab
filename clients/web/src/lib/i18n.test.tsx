import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it } from "vitest";
import { App } from "../App";
import { claimsOf } from "./claims";
import { dictionary, getLocale, setLocale, t } from "./i18n";
import { formatMoney, parseAmount } from "./money";
import { startSession } from "./session";
import { fakeLab } from "../test/fakeFlows";
import { endSession } from "./session";

const jwt = (payload: object): string => `x.${btoa(JSON.stringify(payload)).replace(/=/g, "")}.y`;

describe("dictionaries", () => {
  it("has every key in both languages, with the same placeholders", () => {
    const pt = dictionary["pt-BR"];
    const en = dictionary.en;
    expect(Object.keys(en).sort()).toEqual(Object.keys(pt).sort());
    const holes = (text: string) => [...text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort();
    for (const key of Object.keys(pt) as (keyof typeof pt)[]) {
      expect(en[key], key).not.toBe("");
      expect(holes(en[key]), key).toEqual(holes(pt[key]));
    }
  });

  it("never shows lab or study words to the customer", () => {
    for (const locale of ["pt-BR", "en"] as const) {
      const text = Object.values(dictionary[locale]).join(" ").toLowerCase();
      expect(text).not.toMatch(/laborat|\blab\b|estudo|\bstudy\b/);
    }
  });

  it("interpolates and falls back to the placeholder when a value is missing", () => {
    setLocale("en");
    expect(t("nav.signOutOf", { email: "a@b.c" })).toBe("Sign out a@b.c");
    expect(t("account.version", { version: 3 })).toBe("version 3");
  });
});

describe("formatting follows the language and the bank currency", () => {
  it("formats money per locale and currency", () => {
    setLocale("pt-BR");
    expect(formatMoney(1234.5, "BRL").replace(/\s/g, " ")).toBe("R$ 1.234,50");
    setLocale("en");
    expect(formatMoney(1234.5, "GBP")).toBe("£1,234.50");
    expect(formatMoney(1234.5, "USD")).toBe("$1,234.50");
  });

  it("reads amounts the way each language writes them", () => {
    setLocale("pt-BR");
    expect(parseAmount("1.500,50")).toBe(1500.5);
    setLocale("en");
    expect(parseAmount("1,500.50")).toBe(1500.5);
    expect(parseAmount("0")).toBeUndefined();
  });

  it("switches the document language", () => {
    setLocale("en");
    expect(document.documentElement.lang).toBe("en");
    setLocale("pt-BR");
    expect(document.documentElement.lang).toBe("pt-BR");
    expect(getLocale()).toBe("pt-BR");
  });
});

describe("claims", () => {
  it("reads role and tenant from a token and survives garbage", () => {
    expect(claimsOf(jwt({ role: ["operator"], tenant: "uk" }))).toEqual({ roles: ["operator"], tenant: "uk" });
    expect(claimsOf(jwt({ role: "customer" })).roles).toEqual(["customer"]);
    expect(claimsOf("garbage")).toEqual({ roles: [] });
    expect(claimsOf(undefined)).toEqual({ roles: [] });
  });
});

describe("the shell", () => {
  afterEach(() => {
    endSession();
    sessionStorage.clear();
  });

  const signIn = (role: string, tenant = "default") =>
    startSession({ token: jwt({ role: [role], tenant }), customerId: "00000000-0000-4000-8000-000000000001", email: "ana@example.com", expiresAt: Date.now() + 600_000 });

  it("hides the engineering screens from a customer until she asks for them", async () => {
    signIn("customer");
    localStorage.removeItem("lab.engineering");
    render(<App api={fakeLab({ account: true })} />);
    const nav = screen.getByRole("navigation", { name: "Principal" });
    expect(within(nav).queryByRole("link", { name: /Oficina/ })).toBeNull();
    await userEvent.click(screen.getByRole("checkbox", { name: /detalhes de engenharia/i }));
    expect(within(screen.getByRole("navigation", { name: "Principal" })).getByRole("link", { name: /Oficina/ })).toBeInTheDocument();
    localStorage.removeItem("lab.engineering");
  });

  it("shows them to an operator without a switch", () => {
    signIn("operator");
    render(<App api={fakeLab({ account: true })} />);
    const nav = screen.getByRole("navigation", { name: "Principal" });
    expect(within(nav).getByRole("link", { name: /Oficina/ })).toBeInTheDocument();
    expect(within(nav).queryByRole("checkbox")).toBeNull();
  });

  it("switches to English and back, and the menu follows", async () => {
    signIn("customer");
    render(<App api={fakeLab({ account: true })} />);
    await userEvent.click(screen.getByRole("button", { name: /Menu de/ }));
    await userEvent.click(await screen.findByRole("menuitem", { name: /Idioma/ }));
    await userEvent.click(await screen.findByRole("menuitemradio", { name: "English" }));
    expect(screen.getByRole("navigation", { name: "Main" })).toBeInTheDocument();
    expect(screen.getByRole("heading", { level: 1 })).toHaveTextContent("Your accounts");
    expect(document.title).toBe("Accounts · Meridian");
    await userEvent.click(screen.getByRole("button", { name: /Menu for/ }));
    await userEvent.click(await screen.findByRole("menuitem", { name: /Language/ }));
    await userEvent.click(await screen.findByRole("menuitemradio", { name: /Português|Portuguese/ }));
    expect(screen.getByRole("heading", { level: 1 })).toHaveTextContent("Suas contas");
  });
});

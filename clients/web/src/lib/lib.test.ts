import { describe, expect, it } from "vitest";
import { messageFor } from "./errors";
import { setLocale } from "./i18n";
import { formatMoney, isAccountId, parseAmount } from "./money";
import { forgetAccount, knownAccounts, rememberAccount } from "./storage";

describe("money", () => {
  it("reads Brazilian decimals", () => {
    expect(parseAmount("150,50")).toBe(150.5);
    expect(parseAmount("1.000,00")).toBe(1000);
    expect(parseAmount("12")).toBe(12);
  });

  it.each(["", "0", "-5", "abc", "1,234", "1,5,5"])("refuses %p", (raw) => {
    expect(parseAmount(raw)).toBeUndefined();
  });

  it("formats as BRL", () => {
    expect(formatMoney(1234.5).replace(/\s/g, " ")).toBe("R$ 1.234,50");
  });

  it("recognises account ids", () => {
    expect(isAccountId("0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4b3a")).toBe(true);
    expect(isAccountId("not-an-id")).toBe(false);
  });
});

describe("errors", () => {
  it("maps stable codes to phrases and never leaks detail", () => {
    expect(messageFor({ title: "account.insufficient_funds", detail: "stack trace here" })).toBe("Saldo insuficiente para esta operação.");
    expect(messageFor({ title: "something.new", detail: "secret" })).toBe("Algo não saiu como esperado. Tente novamente.");
    expect(messageFor(undefined)).toBe("Algo não saiu como esperado. Tente novamente.");
  });

  it("tells the person to wait the exact retry time on 429 and 503, in both languages, and never leaks detail", () => {
    const limited = { title: "rate_limited", detail: "internal detail", retryAfterSeconds: 12 };
    const busy = { title: "service_saturated", retryAfterSeconds: 1 };

    expect(messageFor(limited)).toBe("Você está indo rápido demais. Nada foi perdido. Tente de novo em 12 s.");
    expect(messageFor(busy)).toBe("O serviço está ocupado agora e nada foi alterado. Tente de novo em 1 s.");
    expect(messageFor({ title: "rate_limited" })).toContain("5 s");
    setLocale("en");
    try {
      expect(messageFor(limited)).toBe("You are going a little fast. Nothing was lost. Try again in 12 s.");
      expect(messageFor(busy)).toBe("The service is busy right now and nothing was changed. Try again in 1 s.");
      expect(messageFor(limited)).not.toContain("internal detail");
    } finally {
      setLocale("pt-BR");
    }
  });
});

describe("storage", () => {
  const fresh = () => {
    const data = new Map<string, string>();
    return { getItem: (k: string) => data.get(k) ?? null, setItem: (k: string, v: string) => void data.set(k, v) } as Storage;
  };

  it("keeps the newest first without duplicates and forgets", () => {
    const s = fresh();
    rememberAccount("a", s);
    rememberAccount("b", s);
    rememberAccount("a", s);
    expect(knownAccounts(s).map((x) => x.id)).toEqual(["a", "b"]);
    expect(forgetAccount("a", s).map((x) => x.id)).toEqual(["b"]);
  });

  it("survives corrupt storage", () => {
    const s = fresh();
    s.setItem("lab.accounts", "{not json");
    expect(knownAccounts(s)).toEqual([]);
  });
});

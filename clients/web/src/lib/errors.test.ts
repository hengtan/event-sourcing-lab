import { type ErrorCode, errorCodeTemplates, errorCodes, isErrorCode } from "@lab/api-client";
import { describe, expect, it } from "vitest";
import { messageFor } from "./errors";
import { setLocale } from "./i18n";
import { en } from "./locales/en";
import { pt } from "./locales/pt";

const translatedCodes = (dictionary: Record<string, string>): string[] =>
  Object.keys(dictionary)
    .filter((key) => key.startsWith("error."))
    .map((key) => key.slice("error.".length));

describe("error translations against the generated catalog", () => {
  it.each([
    ["pt-BR", pt],
    ["en", en],
  ] as const)("every error.* key in %s names a code a service can answer", (_, dictionary) => {
    const unknown = translatedCodes(dictionary).filter((code) => !isErrorCode(code));
    expect(unknown).toEqual([]);
  });

  it("translates the same codes in both languages", () => {
    expect(translatedCodes(en).sort()).toEqual(translatedCodes(pt).sort());
  });

  it("knows the codes the console branches on", () => {
    for (const code of ["rate_limited", "tenant_quota_exceeded", "service_saturated", "tenant_quota_unavailable", "session.expired"]) {
      expect(errorCodes).toContain(code);
    }
  });

  it("accepts the code a template answers, such as http.408, and never the template itself", () => {
    const timeout: ErrorCode = "http.408";
    expect(errorCodeTemplates).toContain("http.{status}");
    expect(errorCodes).not.toContain("http.{status}");
    expect(isErrorCode(timeout)).toBe(true);
    expect(isErrorCode("http.502")).toBe(true);
    expect(isErrorCode("http.{status}")).toBe(false);
    expect(isErrorCode("http.timeout")).toBe(false);
    expect(isErrorCode("http.4080")).toBe(false);
  });

  it("refuses a value that is not in the catalog", () => {
    expect(isErrorCode("account.no_such_code")).toBe(false);
    expect(isErrorCode(undefined)).toBe(false);
  });

  it("shows the translation of a cataloged code and the fallback for an unknown one", () => {
    setLocale("en");
    expect(messageFor({ title: "account.insufficient_funds" })).toBe(en["error.account.insufficient_funds"]);
    expect(messageFor({ title: "account.no_such_code" })).toBe(en["common.fallback"]);
  });
});

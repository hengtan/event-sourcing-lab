import { afterEach, describe, expect, it, vi } from "vitest";
import { demoGuideUrl, docsUrl } from "./links";

afterEach(() => vi.unstubAllEnvs());

describe("docsUrl", () => {
  it("has no address until the build names one", () => {
    expect(docsUrl()).toBeUndefined();
  });

  it("keeps a path on the console's own origin and an absolute web address", () => {
    vi.stubEnv("VITE_LAB_DOCS_URL", "/docs/");
    expect(docsUrl()).toBe("/docs/");
    vi.stubEnv("VITE_LAB_DOCS_URL", "https://docs.example.com/en/");
    expect(docsUrl()).toBe("https://docs.example.com/en/");
  });

  it.each(["javascript:alert(1)", "//evil.example/docs", "docs/"])("shows no link for %j", (raw) => {
    vi.stubEnv("VITE_LAB_DOCS_URL", raw);
    expect(docsUrl()).toBeUndefined();
  });
});

describe("demoGuideUrl", () => {
  it("has no address until the build names one, even when only the Portuguese page is set", () => {
    expect(demoGuideUrl("en")).toBeUndefined();
    vi.stubEnv("VITE_LAB_DEMO_GUIDE_URL_PT", "https://example.com/pt/demo");
    expect(demoGuideUrl("pt-BR")).toBeUndefined();
  });

  it("uses the reader's language when the build names a page for it and the general page otherwise", () => {
    vi.stubEnv("VITE_LAB_DEMO_GUIDE_URL", "https://example.com/en/demo#users");
    expect(demoGuideUrl("en")).toBe("https://example.com/en/demo#users");
    expect(demoGuideUrl("pt-BR")).toBe("https://example.com/en/demo#users");
    vi.stubEnv("VITE_LAB_DEMO_GUIDE_URL_PT", "https://example.com/pt/demo#usuarios");
    expect(demoGuideUrl("pt-BR")).toBe("https://example.com/pt/demo#usuarios");
    expect(demoGuideUrl("en")).toBe("https://example.com/en/demo#users");
  });

  it("falls back to the general page when the Portuguese one is not a safe link", () => {
    vi.stubEnv("VITE_LAB_DEMO_GUIDE_URL", "https://example.com/en/demo");
    vi.stubEnv("VITE_LAB_DEMO_GUIDE_URL_PT", "javascript:alert(1)");
    expect(demoGuideUrl("pt-BR")).toBe("https://example.com/en/demo");
  });
});

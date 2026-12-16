import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { baseSecurityHeaders, buildCsp } from "./csp";
import { isPlainEmail, isSafeSegment, isUuid, requireUuid } from "./ids";
import { sanitizeKnownAccounts } from "./knownAccounts";
import { requestGuard } from "./requestGuard";
import { EMPTY_STYLE_HASH, SONNER_2_0_8_STYLE_HASH } from "./styleHashes";
import { safeHttpUrl, safeLinkUrl } from "./urls";

const id = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4b3a";

describe("identifiers", () => {
  it("accepts only canonical uuids", () => {
    expect(isUuid(id)).toBe(true);
    for (const bad of ["", "x", `${id}/..`, `${id} `, "../etc/passwd", 7, undefined, null]) expect(isUuid(bad)).toBe(false);
    expect(() => requireUuid("nope")).toThrow();
    expect(requireUuid(id.toUpperCase())).toBe(id);
  });

  it("refuses segments that could change the path", () => {
    for (const bad of ["", ".", "..", "a/b", "a%2Fb", "a b", "a?x=1", "a#b", "a\\b", "<script>", "a".repeat(129)]) expect(isSafeSegment(bad)).toBe(false);
    expect(isSafeSegment("SKU-1_a.b~c")).toBe(true);
  });

  it("refuses e-mails with control characters and keeps markup as plain text for the renderer to escape", () => {
    expect(isPlainEmail("a@b.c")).toBe(true);
    expect(isPlainEmail("<img/src=x/onerror=1>@x.io")).toBe(true);
    expect(isPlainEmail("a@b\n.c")).toBe(false);
  });
});

describe("request guard", () => {
  const guard = (strict: boolean) => requestGuard({ allowedOrigins: ["http://localhost:5080"], strictIds: strict, nonUuidIdPaths: ["/tenants/{id}/settings"] });
  const call = (url: string, params: Record<string, unknown> = {}, schemaPath = "/accounts/{id}/ledger") =>
    guard(true).onRequest({ request: new Request(url), schemaPath, params: { path: params } });

  it("lets a clean request through", () => {
    expect(call(`http://localhost:5080/accounts/${id}/ledger`, { id })).toBeUndefined();
  });

  it.each([
    ["http://localhost:5080/accounts/..%2Fadmin/ledger", { id }],
    ["http://localhost:5080/accounts/a%20b/ledger", { id }],
    ["http://evil.example/accounts/x/ledger", { id }],
  ])("refuses %s", async (url, params) => {
    const refused = call(url, params);
    expect(refused?.status).toBe(400);
  });

  it("refuses a non uuid id in strict mode and allows it when the path is exempt or strict is off", () => {
    expect(call("http://localhost:5080/accounts/x/ledger", { id: "x" })?.status).toBe(400);
    expect(call("http://localhost:5080/tenants/uk/settings", { id: "uk" }, "/tenants/{id}/settings")).toBeUndefined();
    expect(guard(false).onRequest({ request: new Request("http://localhost:5080/accounts/x/ledger"), schemaPath: "/accounts/{id}/ledger", params: { path: { id: "x" } } })).toBeUndefined();
  });

  it("answers with a problem document the client already understands", async () => {
    const refused = call("http://localhost:5080/accounts/a%20b/ledger", { id });
    expect(refused?.headers.get("content-type")).toBe("application/problem+json");
    expect((await refused!.json()).title).toBe("client.invalid_identifier");
  });
});

describe("local storage is not trusted", () => {
  it("keeps only well formed, unique accounts, at most twelve", () => {
    const many = Array.from({ length: 20 }, (_, i) => ({ id: `acc-${i}`, openedAt: "2026-01-01T00:00:00Z" }));
    expect(sanitizeKnownAccounts(many)).toHaveLength(12);
    const dirty = [{ id: "a-1", openedAt: "2026-01-01T00:00:00Z" }, { id: "a-1" }, { id: "<img src=x>" }, { id: "../x" }, null, 7, { id: 3 }, { id: "b-2", openedAt: "garbage" }];
    expect(sanitizeKnownAccounts(dirty)).toEqual([
      { id: "a-1", openedAt: "2026-01-01T00:00:00Z" },
      { id: "b-2", openedAt: new Date(0).toISOString() },
    ]);
    expect(sanitizeKnownAccounts({ id: "a" })).toEqual([]);
  });
});

describe("links", () => {
  it("never lets a link carry a script scheme", () => {
    expect(safeHttpUrl("javascript:alert(1)", "http://fallback")).toBe("http://fallback");
    expect(safeHttpUrl("https://jaeger.example.com/", "http://fallback")).toBe("https://jaeger.example.com");
  });

  it("keeps a path on the console's own origin and an absolute web address", () => {
    expect(safeLinkUrl("/docs/", "")).toBe("/docs/");
    expect(safeLinkUrl(" /docs/en/?tab=1#top ", "")).toBe("/docs/en/?tab=1#top");
    expect(safeLinkUrl("https://example.com/guide/demo.md#users", "")).toBe("https://example.com/guide/demo.md#users");
    expect(safeLinkUrl(undefined, "/fallback")).toBe("/fallback");
    expect(safeLinkUrl("   ", "/fallback")).toBe("/fallback");
  });

  it.each([
    "javascript:alert(1)",
    "data:text/html,<script>alert(1)</script>",
    "//evil.example/docs",
    "/\\evil.example/docs",
    "/\t/evil.example/docs",
    "\\\\evil.example",
    "docs/",
    "mailto:someone@example.com",
  ])("refuses %j as a link target", (raw) => {
    expect(safeLinkUrl(raw, "/fallback")).toBe("/fallback");
  });
});

describe("content security policy", () => {
  it("is strict in production", () => {
    const csp = buildCsp({ upgradeInsecureRequests: true });
    for (const required of ["default-src 'self'", "script-src 'self'", "style-src 'self'", "object-src 'none'", "base-uri 'none'", "form-action 'self'", "frame-ancestors 'none'", "connect-src 'self'", "upgrade-insecure-requests"]) expect(csp).toContain(required);
    expect(csp).not.toMatch(/unsafe-inline|unsafe-eval|\*/);
    expect(csp.match(/connect-src [^;]*/)![0]).toBe("connect-src 'self'");
    expect(csp.match(/style-src [^;]*/)![0]).toBe(`style-src 'self' '${EMPTY_STYLE_HASH}' '${SONNER_2_0_8_STYLE_HASH}'`);
  });

  it("only relaxes styles and sockets in development, never scripts", () => {
    const csp = buildCsp({ development: true, scriptHashes: ["sha256-abc"] });
    expect(csp).toContain("style-src 'self' 'unsafe-inline'");
    expect(csp).toContain("script-src 'self' 'sha256-abc'");
    expect(csp).not.toContain("unsafe-eval");
    expect(csp).toMatch(/script-src[^;]*$|script-src [^;]*;/);
    expect(csp.match(/script-src [^;]*/)![0]).not.toContain("unsafe-inline");
  });

  it("matches the policy shipped in the deploy files", () => {
    const production = buildCsp({ upgradeInsecureRequests: true });
    for (const file of ["Caddyfile", "security-headers.conf"]) {
      const text = readFileSync(resolve(process.cwd(), "deploy", file), "utf8");
      expect(text, file).toContain(`"${production}"`);
      for (const [name, value] of Object.entries(baseSecurityHeaders)) expect(text, `${file} ${name}`).toContain(`${name} "${value}"`);
    }
  });
});

describe("style hashes", () => {
  it("the empty hash is the hash of an empty style element", async () => {
    const digest = await crypto.subtle.digest("SHA-256", new Uint8Array());
    expect(`sha256-${btoa(String.fromCharCode(...new Uint8Array(digest)))}`).toBe(EMPTY_STYLE_HASH);
  });
});

describe("session", () => {
  const live = () => ({ customerId: "c-1", tenantId: "default", email: "ana@example.com", roles: ["customer"], expiresAt: Date.now() + 3_600_000 });
  const probeOf = (answer: unknown) => vi.fn(async () => answer as never);

  beforeEach(() => {
    vi.resetModules();
    sessionStorage.clear();
    localStorage.clear();
    vi.useFakeTimers({ toFake: ["Date", "setInterval", "clearInterval"] });
  });
  afterEach(() => vi.useRealTimers());

  it("never writes the session anywhere the page can read it back, not even when the page goes away", async () => {
    const s = await import("../session");
    s.startSession(live());
    window.dispatchEvent(new Event("pagehide"));
    document.dispatchEvent(new Event("visibilitychange"));
    expect(JSON.stringify({ ...sessionStorage, ...localStorage })).toBe("{}");
    expect(document.cookie).toBe("");
    expect(s.getSession()?.customerId).toBe("c-1");
  });

  it("holds no credential at all: the session is a profile", async () => {
    const s = await import("../session");
    s.startSession({ ...live(), token: "aaa.bbb.ccc", refreshToken: "r" } as never);
    expect(Object.keys(s.getSession()!).sort()).toEqual(["customerId", "email", "expiresAt", "roles", "tenantId"]);
  });

  it("restores the session after a reload by asking the BFF, which is what fixes the reload logout", async () => {
    const s = await import("../session");
    const probe = probeOf({ kind: "session", session: live() });
    s.configureSession({ probe, revoke: vi.fn() });
    expect(s.isSessionReady()).toBe(false);
    await s.bootstrapSession();
    expect(probe).toHaveBeenCalledTimes(1);
    expect(s.isSessionReady()).toBe(true);
    expect(s.getSession()?.email).toBe("ana@example.com");
  });

  it("starts signed out when the BFF has no session for the cookie, or cannot be reached", async () => {
    const s = await import("../session");
    s.configureSession({ probe: probeOf({ kind: "none" }), revoke: vi.fn() });
    await s.bootstrapSession();
    expect(s.isSessionReady()).toBe(true);
    expect(s.getSession()).toBeUndefined();

    vi.resetModules();
    const down = await import("../session");
    down.configureSession({ probe: vi.fn(async () => { throw new Error("offline"); }), revoke: vi.fn() });
    await down.bootstrapSession();
    expect(down.isSessionReady()).toBe(true);
    expect(down.getSession()).toBeUndefined();
  });

  it("ends at the absolute expiry the BFF reported", async () => {
    const s = await import("../session");
    s.startSession({ ...live(), expiresAt: Date.now() + 1_000 });
    expect(s.getSession()).toBeDefined();
    vi.advanceTimersByTime(1_000);
    expect(s.getSession()).toBeUndefined();
    expect(s.getSignOutReason()).toBe("expired");
  });

  it("signs out after the idle limit, flags it, revokes the cookie session, and activity keeps it alive", async () => {
    const s = await import("../session");
    const revoke = vi.fn();
    s.configureSession({ probe: probeOf({ kind: "none" }), revoke });
    s.startSession(live());
    vi.advanceTimersByTime(s.IDLE_TIMEOUT_MS - 1_000);
    window.dispatchEvent(new Event("keydown"));
    vi.advanceTimersByTime(s.IDLE_TIMEOUT_MS - 1_000);
    expect(s.getSession()).toBeDefined();
    expect(revoke).not.toHaveBeenCalled();
    vi.advanceTimersByTime(2_000);
    expect(s.getSession()).toBeUndefined();
    expect(s.getSignOutReason()).toBe("idle");
    expect(revoke).toHaveBeenCalledTimes(1);
    expect(sessionStorage.getItem("lab.session.ended")).toBe("idle");
    s.startSession(live());
    expect(s.getSignOutReason()).toBeUndefined();
  });

  it("keeps the server idle timer from expiring a person who is reading: one request about every four minutes while active, none while idle", async () => {
    const s = await import("../session");
    const probe = probeOf({ kind: "session", session: live() });
    s.configureSession({ probe, revoke: vi.fn() });
    s.startSession(live());
    await vi.advanceTimersByTimeAsync(s.KEEPALIVE_EVERY_MS + 6_000);
    expect(probe).not.toHaveBeenCalled();
    window.dispatchEvent(new Event("keydown"));
    await vi.advanceTimersByTimeAsync(6_000);
    expect(probe).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(s.KEEPALIVE_EVERY_MS);
    expect(probe).toHaveBeenCalledTimes(1);
  });

  it("signs out with expired when the keepalive learns the session is gone", async () => {
    const s = await import("../session");
    s.configureSession({ probe: probeOf({ kind: "none" }), revoke: vi.fn() });
    s.startSession(live());
    window.dispatchEvent(new Event("keydown"));
    await vi.advanceTimersByTimeAsync(s.KEEPALIVE_EVERY_MS + 6_000);
    window.dispatchEvent(new Event("keydown"));
    await vi.advanceTimersByTimeAsync(6_000);
    expect(s.getSession()).toBeUndefined();
    expect(s.getSignOutReason()).toBe("expired");
  });

  it("clears everything on sign out and on 401, and remembers why", async () => {
    const s = await import("../session");
    s.startSession(live());
    s.endSession();
    expect(s.getSession()).toBeUndefined();
    expect(s.getSignOutReason()).toBeUndefined();
    s.startSession(live());
    s.endSession(undefined, "unauthorized");
    expect(s.getSignOutReason()).toBe("unauthorized");
  });

  it("ignores an invalid session instead of keeping it", async () => {
    const s = await import("../session");
    s.startSession({ ...live(), email: "a@b\n.c" });
    expect(s.getSession()).toBeUndefined();
  });
});

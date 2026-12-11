import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createLabClient } from "@lab/api-client";
import { createRenewer, RENEW_LEAD_MS, RETRY_MS, renewAt, type Exchange, type Renewer } from "./renewal";
import { endSession, getEpoch, recordActivity, getRefreshToken, getSession, getSignOutReason, getToken, onTokenRotated, startSession } from "./session";

const START = new Date("2026-12-10T12:00:00Z").getTime();
const seconds = (n: number) => n * 1000;

let renewer: Renewer | undefined;

const signIn = (lifetime = 300, token = "access-1", refreshToken = "refresh-1") =>
  startSession({ token, refreshToken, customerId: "c-1", email: "ana@example.com", expiresAt: Date.now() + seconds(lifetime) });

const renewed = (n: number, lifetime = 300): Exchange => ({ kind: "renewed", token: `access-${n}`, refreshToken: `refresh-${n}`, expiresInSeconds: lifetime });

beforeEach(() => {
  vi.useFakeTimers();
  vi.setSystemTime(START);
  sessionStorage.clear();
});

afterEach(() => {
  renewer?.stop();
  renewer = undefined;
  endSession();
  vi.useRealTimers();
});

describe("renewal timing", () => {
  it("renews one lead before expiry, never earlier", () => {
    expect(renewAt(START + seconds(300), START)).toBe(START + seconds(300) - RENEW_LEAD_MS);
    expect(renewAt(START + seconds(60), START)).toBe(START + seconds(48));
    expect(renewAt(START - 1, START)).toBe(START);
  });
});

describe("silent renewal", () => {
  it("renews about sixty seconds before the access token expires and keeps going, rotating the refresh token each time", async () => {
    let n = 1;
    const exchange = vi.fn(async () => renewed(++n));
    renewer = createRenewer(exchange);
    signIn();

    await vi.advanceTimersByTimeAsync(seconds(239));
    expect(exchange).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(seconds(2));

    expect(exchange).toHaveBeenCalledTimes(1);
    expect(exchange).toHaveBeenLastCalledWith("refresh-1");
    expect(getToken()).toBe("access-2");
    expect(getRefreshToken()).toBe("refresh-2");
    expect(getSession()?.expiresAt).toBe(START + seconds(240 + 300));

    await vi.advanceTimersByTimeAsync(seconds(240));
    expect(exchange).toHaveBeenCalledTimes(2);
    expect(exchange).toHaveBeenLastCalledWith("refresh-2");
    expect(getToken()).toBe("access-3");
  });

  it("keeps a session alive far past the lifetime of any single access token", async () => {
    let n = 1;
    renewer = createRenewer(vi.fn(async () => renewed(++n)));
    signIn();

    for (let minute = 0; minute < 60; minute++) {
      await vi.advanceTimersByTimeAsync(seconds(60));
      recordActivity();
    }

    expect(getSession()).toBeDefined();
    expect(getSession()!.expiresAt).toBeGreaterThan(Date.now());
    expect(getSignOutReason()).toBeUndefined();
  });

  it("works with a one minute token by renewing a fifth of the way before the end", async () => {
    const exchange = vi.fn(async () => renewed(2, 60));
    renewer = createRenewer(exchange);
    signIn(60);

    await vi.advanceTimersByTimeAsync(seconds(47));
    expect(exchange).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(seconds(2));
    expect(exchange).toHaveBeenCalledTimes(1);
  });

  it("does not move the idle clock, so renewal cannot keep an abandoned tab signed in forever", async () => {
    let n = 1;
    const revoke = vi.fn();
    renewer = createRenewer(vi.fn(async () => renewed(++n)), revoke);
    signIn();

    await vi.advanceTimersByTimeAsync(seconds(15 * 60 + 10));

    expect(getSession()).toBeUndefined();
    expect(getSignOutReason()).toBe("idle");
    expect(revoke).toHaveBeenCalledTimes(1);
    expect(revoke.mock.calls[0]?.[0].refreshToken).toMatch(/^refresh-/);
  });

  it("revokes nothing on a normal sign out", () => {
    const revoke = vi.fn();
    renewer = createRenewer(vi.fn(), revoke);
    signIn();
    endSession();
    expect(revoke).not.toHaveBeenCalled();
  });

  it("tells stream listeners about each new token, and the login epoch does not change", async () => {
    renewer = createRenewer(vi.fn(async () => renewed(2)));
    const heard = vi.fn();
    const stop = onTokenRotated(heard);
    signIn();
    const epoch = getEpoch();

    await vi.advanceTimersByTimeAsync(seconds(241));

    expect(heard).toHaveBeenCalledTimes(1);
    expect(getEpoch()).toBe(epoch);
    stop();
  });
});

describe("single flight", () => {
  it("makes one exchange for any number of concurrent renewals and gives them all the answer", async () => {
    let finish: (e: Exchange) => void = () => undefined;
    const exchange = vi.fn(() => new Promise<Exchange>((resolve) => (finish = resolve)));
    renewer = createRenewer(exchange);
    signIn();

    const all = Promise.all([renewer.renew("access-1"), renewer.renew("access-1"), renewer.renew("access-1"), renewer.renew()]);
    finish(renewed(2));

    expect(await all).toEqual([true, true, true, true]);
    expect(exchange).toHaveBeenCalledTimes(1);
  });

  it("does not exchange again for a request that was refused with a token already replaced", async () => {
    const exchange = vi.fn(async () => renewed(2));
    renewer = createRenewer(exchange);
    signIn();
    await renewer.renew("access-1");

    expect(await renewer.renew("access-1")).toBe(true);
    expect(exchange).toHaveBeenCalledTimes(1);
  });

  it("starts a new exchange once the previous one is done", async () => {
    let n = 1;
    const exchange = vi.fn(async () => renewed(++n));
    renewer = createRenewer(exchange);
    signIn();

    await renewer.renew("access-1");
    await renewer.renew("access-2");

    expect(exchange).toHaveBeenCalledTimes(2);
    expect(exchange).toHaveBeenLastCalledWith("refresh-2");
  });
});

describe("the typed client with the renewer, the way the console wires them", () => {
  it("renews once for many concurrent 401s and retries each request exactly once with the new token", async () => {
    const exchange = vi.fn(async () => renewed(2));
    renewer = createRenewer(exchange);
    signIn();
    const calls: (string | null)[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: Request) => {
        calls.push(input.headers.get("Authorization"));
        return input.headers.get("Authorization") === "Bearer access-2"
          ? new Response("[]", { status: 200, headers: { "content-type": "application/json" } })
          : new Response(JSON.stringify({ title: "unauthorized" }), { status: 401, headers: { "content-type": "application/problem+json" } });
      }),
    );
    const lab = createLabClient({}, { token: getToken, refresh: (rejected) => renewer!.renew(rejected), onUnauthorized: () => endSession(undefined, "unauthorized") });

    const results = await Promise.all([1, 2, 3, 4].map(() => lab.accounts.GET("/accounts", { params: { header: {} } })));

    expect(results.map((r) => r.response.status)).toEqual([200, 200, 200, 200]);
    expect(exchange).toHaveBeenCalledTimes(1);
    expect(calls.filter((c) => c === "Bearer access-1").length).toBe(4);
    expect(calls.filter((c) => c === "Bearer access-2").length).toBe(4);
    expect(getSession()).toBeDefined();
    vi.unstubAllGlobals();
  });
});

describe("when the renewal fails", () => {
  it("signs out with the expired reason when the refresh token is rejected", async () => {
    renewer = createRenewer(vi.fn(async (): Promise<Exchange> => ({ kind: "rejected" })));
    signIn();

    await vi.advanceTimersByTimeAsync(seconds(241));

    expect(getSession()).toBeUndefined();
    expect(getSignOutReason()).toBe("expired");
  });

  it("signs out when the refresh is rejected during a request-triggered renewal too", async () => {
    renewer = createRenewer(vi.fn(async (): Promise<Exchange> => ({ kind: "rejected" })));
    signIn();

    expect(await renewer.renew("access-1")).toBe(false);

    expect(getSignOutReason()).toBe("expired");
  });

  it("stays signed in and tries again soon when the server is unreachable, then recovers", async () => {
    const exchange = vi
      .fn<(refresh: string) => Promise<Exchange>>()
      .mockRejectedValueOnce(new Error("network"))
      .mockResolvedValueOnce({ kind: "unavailable" })
      .mockResolvedValue(renewed(2));
    renewer = createRenewer(exchange);
    signIn();

    await vi.advanceTimersByTimeAsync(seconds(241));
    expect(exchange).toHaveBeenCalledTimes(1);
    expect(getSession()).toBeDefined();
    expect(getSignOutReason()).toBeUndefined();

    await vi.advanceTimersByTimeAsync(RETRY_MS + 100);
    expect(exchange).toHaveBeenCalledTimes(2);
    expect(getToken()).toBe("access-1");

    await vi.advanceTimersByTimeAsync(RETRY_MS + 100);
    expect(exchange).toHaveBeenCalledTimes(3);
    expect(getToken()).toBe("access-2");
    expect(getSession()).toBeDefined();
  });

  it("signs out through the normal expiry when the session has no refresh token to renew with", async () => {
    const exchange = vi.fn();
    renewer = createRenewer(exchange);
    startSession({ token: "access-1", customerId: "c-1", email: "ana@example.com", expiresAt: Date.now() + seconds(300) });

    await vi.advanceTimersByTimeAsync(seconds(305));

    expect(exchange).not.toHaveBeenCalled();
    expect(getSession()).toBeUndefined();
    expect(getSignOutReason()).toBe("expired");
  });

  it("keeps the session when the access token already expired but a refresh token exists, and renews on wake", async () => {
    const exchange = vi.fn(async () => renewed(2));
    renewer = createRenewer(exchange);
    signIn();
    const timers = vi.getTimerCount();
    expect(timers).toBeGreaterThan(0);

    vi.setSystemTime(START + seconds(600));
    document.dispatchEvent(new Event("visibilitychange"));
    await vi.advanceTimersByTimeAsync(1);

    expect(exchange).toHaveBeenCalledTimes(1);
    expect(getToken()).toBe("access-2");
  });
});

describe("where the refresh token lives", () => {
  it("never reaches sessionStorage or localStorage, even when the page is hidden to be reloaded", () => {
    renewer = createRenewer(vi.fn());
    signIn(300, "access-1", "refresh-secret-value");

    window.dispatchEvent(new Event("pagehide"));
    document.dispatchEvent(new Event("visibilitychange"));
    Object.defineProperty(document, "visibilityState", { configurable: true, get: () => "hidden" });
    document.dispatchEvent(new Event("visibilitychange"));
    Object.defineProperty(document, "visibilityState", { configurable: true, get: () => "visible" });

    const dump = JSON.stringify({ ...sessionStorage }) + JSON.stringify({ ...localStorage });
    expect(dump).toContain("access-1");
    expect(dump).not.toContain("refresh-secret-value");
  });

  it("is not adopted from storage after a reload, even if somebody planted one there", async () => {
    sessionStorage.setItem(
      "lab.session",
      JSON.stringify({ token: "access-9", refreshToken: "planted", customerId: "c-1", email: "ana@example.com", expiresAt: Date.now() + seconds(120), activityAt: Date.now() }),
    );
    vi.resetModules();

    const reloaded = await import("./session");

    expect(reloaded.getToken()).toBe("access-9");
    expect(reloaded.getRefreshToken()).toBeUndefined();
    reloaded.endSession();
  });
});

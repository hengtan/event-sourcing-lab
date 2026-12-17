import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { Probe, Session } from "./session";

const live = (): Session => ({ customerId: "c-1", tenantId: "default", email: "ana@example.com", roles: ["customer"], expiresAt: Date.now() + 3_600_000 });
const answering = (answer: Probe) => ({ probe: vi.fn(async () => answer), revoke: vi.fn() });

describe("warming the first screen at page load", () => {
  beforeEach(() => {
    vi.resetModules();
    sessionStorage.clear();
    localStorage.clear();
  });
  afterEach(() => vi.useRealTimers());

  it("runs only once the BFF confirms a session, and the page learns it is signed in only when the warm-up is done", async () => {
    const s = await import("./session");
    let finish!: () => void;
    const warm = vi.fn((_session: Session) => new Promise<void>((resolve) => (finish = resolve)));
    s.configureSession(answering({ kind: "session", session: live() }));
    s.warmBeforeSignedIn(warm);

    const booting = s.bootstrapSession();
    await vi.waitFor(() => expect(warm).toHaveBeenCalledTimes(1));

    expect(warm.mock.calls[0]![0]).toMatchObject({ customerId: "c-1" });
    expect(s.isSessionReady()).toBe(false);
    expect(s.getSession()).toBeUndefined();
    finish();
    await booting;
    expect(s.isSessionReady()).toBe(true);
    expect(s.getSession()?.customerId).toBe("c-1");
  });

  it("still runs when it is registered after the boot started, as main.tsx does once lab.ts has already called bootstrapSession", async () => {
    const s = await import("./session");
    let answer!: (probe: Probe) => void;
    s.configureSession({ probe: vi.fn(() => new Promise<Probe>((resolve) => (answer = resolve))), revoke: vi.fn() });

    const booting = s.bootstrapSession();
    const warm = vi.fn(async (_session: Session) => undefined);
    s.warmBeforeSignedIn(warm);
    answer({ kind: "session", session: live() });
    await booting;

    expect(warm).toHaveBeenCalledTimes(1);
    expect(s.getSession()?.customerId).toBe("c-1");
  });

  it("never runs for a visitor without a session, nor when the BFF cannot be reached", async () => {
    for (const answer of [{ kind: "none" }, { kind: "unavailable" }] as const) {
      vi.resetModules();
      const s = await import("./session");
      const warm = vi.fn(async () => undefined);
      s.configureSession(answering(answer));
      s.warmBeforeSignedIn(warm);

      await s.bootstrapSession();

      expect(warm).not.toHaveBeenCalled();
      expect(s.isSessionReady()).toBe(true);
      expect(s.getSession()).toBeUndefined();
    }
  });

  it("stops waiting after WARM_MAX_MS, so a slow fetch never holds a signed-in person on the boot screen", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    const s = await import("./session");
    s.configureSession(answering({ kind: "session", session: live() }));
    s.warmBeforeSignedIn(() => new Promise<void>(() => undefined));

    const booting = s.bootstrapSession();
    await vi.advanceTimersByTimeAsync(s.WARM_MAX_MS - 1);
    expect(s.isSessionReady()).toBe(false);
    await vi.advanceTimersByTimeAsync(1);
    await booting;

    expect(s.isSessionReady()).toBe(true);
    expect(s.getSession()?.customerId).toBe("c-1");
  });

  it("lets the person in at once when the warm-up fails or throws, without waiting out WARM_MAX_MS", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    for (const warm of [() => Promise.reject(new TypeError("Failed to fetch")), () => { throw new Error("broken"); }]) {
      vi.resetModules();
      const s = await import("./session");
      s.configureSession(answering({ kind: "session", session: live() }));
      s.warmBeforeSignedIn(warm as () => Promise<void>);

      await s.bootstrapSession();

      expect(s.getSession()?.customerId).toBe("c-1");
    }
  });
});

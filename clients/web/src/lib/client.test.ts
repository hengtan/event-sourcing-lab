import { createBffClient, createLabClient } from "@lab/api-client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const reply = (status: number, body?: unknown) =>
  new Response(body === undefined ? null : JSON.stringify(body), { status, headers: { "content-type": status >= 400 ? "application/problem+json" : "application/json" } });

let seen: { url: string; method: string; auth: string | null; body: string; csrf: string | null; credentials: string; origin: string | null }[];
let responses: (Response | ((request: Request) => Response))[];

beforeEach(() => {
  seen = [];
  responses = [];
  vi.stubGlobal(
    "fetch",
    vi.fn(async (input: Request | string) => {
      const request = input as Request;
      seen.push({ url: request.url, method: request.method, auth: request.headers.get("Authorization"), body: await request.clone().text(), csrf: request.headers.get("X-Lab-Csrf"), credentials: request.credentials, origin: request.headers.get("Origin") });
      const next = responses.shift() ?? reply(500);
      return typeof next === "function" ? next(request) : next;
    }),
  );
});

afterEach(() => vi.unstubAllGlobals());

const body = { holder: "Ana", currency: "BRL" };

describe("the typed client when the access token was refused", () => {
  it("renews once, sends the same request again with the new token and returns that answer", async () => {
    let token = "old";
    const refresh = vi.fn(async (rejected: string) => {
      token = "new";
      return rejected === "old";
    });
    const onUnauthorized = vi.fn();
    const lab = createLabClient({}, { token: () => token, refresh, onUnauthorized });
    responses = [reply(401, { title: "x" }), reply(201, { id: "a-1" })];

    const result = await lab.accounts.POST("/accounts", { params: { header: { "Idempotency-Key": "k-1" } }, body } as never);

    expect(result.response.status).toBe(201);
    expect(refresh).toHaveBeenCalledTimes(1);
    expect(onUnauthorized).not.toHaveBeenCalled();
    expect(seen.map((s) => s.auth)).toEqual(["Bearer old", "Bearer new"]);
    expect(seen[1]?.body).toBe(seen[0]?.body);
    expect(seen[1]?.body).toContain("Ana");
  });

  it("retries only once: a second 401 is reported and nothing loops", async () => {
    let token = "old";
    const refresh = vi.fn(async () => {
      token = "new";
      return true;
    });
    const onUnauthorized = vi.fn();
    const lab = createLabClient({}, { token: () => token, refresh, onUnauthorized });
    responses = [reply(401, { title: "x" }), reply(401, { title: "x" }), reply(200, {})];

    const result = await lab.accounts.GET("/accounts", { params: { header: {} } });

    expect(result.response.status).toBe(401);
    expect(seen.length).toBe(2);
    expect(refresh).toHaveBeenCalledTimes(1);
    expect(onUnauthorized).toHaveBeenCalledTimes(1);
  });

  it("reports the 401 and does not retry when the renewal fails", async () => {
    const refresh = vi.fn(async () => false);
    const onUnauthorized = vi.fn();
    const lab = createLabClient({}, { token: () => "old", refresh, onUnauthorized });
    responses = [reply(401, { title: "x" })];

    const result = await lab.accounts.GET("/accounts", { params: { header: {} } });

    expect(result.response.status).toBe(401);
    expect(seen.length).toBe(1);
    expect(onUnauthorized).toHaveBeenCalledTimes(1);
  });

  it("never tries to renew for the session routes, and leaves a 401 from the refresh route to the caller", async () => {
    const refresh = vi.fn(async () => true);
    const onUnauthorized = vi.fn();
    const lab = createLabClient({}, { token: () => "old", refresh, onUnauthorized });
    responses = [reply(401, { title: "identity.invalid_credentials" }), reply(401, { title: "identity.invalid_refresh_token" })];

    const login = await lab.identity.POST("/sessions", { body: { email: "a@b.c", password: "x" } });
    const renewal = await lab.identity.POST("/sessions/refresh", { body: { refreshToken: "r" } });

    expect(login.response.status).toBe(401);
    expect(renewal.response.status).toBe(401);
    expect(refresh).not.toHaveBeenCalled();
    expect(seen.length).toBe(2);
    expect(onUnauthorized).toHaveBeenCalledTimes(1);
  });

  it("does not renew for a request that brought its own Authorization header", async () => {
    const refresh = vi.fn(async () => true);
    const onUnauthorized = vi.fn();
    const lab = createLabClient({}, { token: () => "mine", refresh, onUnauthorized });
    responses = [reply(401, { title: "x" })];

    await lab.accounts.GET("/accounts", { params: { header: {} }, headers: { Authorization: "Bearer theirs" } });

    expect(refresh).not.toHaveBeenCalled();
    expect(onUnauthorized).toHaveBeenCalledTimes(1);
  });
});

describe("the BFF client", () => {
  const origin = "https://app.example.com";

  it("calls /api/<service> on the page origin with the cookie, never with an Authorization header", async () => {
    const lab = createBffClient({ origin });
    responses = [reply(200, [])];

    await lab.accounts.GET("/accounts", { params: { header: {} } });

    expect(seen[0]?.url).toBe("https://app.example.com/api/accounts/accounts");
    expect(seen[0]?.auth).toBeNull();
    expect(seen[0]?.credentials).toBe("same-origin");
  });

  it("puts the CSRF header on every unsafe method of every service and on none of the safe ones", async () => {
    const lab = createBffClient({ origin });
    responses = [reply(200, []), reply(201, { accountId: "a" }), reply(204), reply(200, {})];

    await lab.accounts.GET("/accounts", { params: { header: {} } });
    await lab.accounts.POST("/accounts", { params: { header: { "Idempotency-Key": "k" } }, body } as never);
    await lab.identity.DELETE("/sessions/current", { params: { header: {} } });
    await lab.bff.GET("/bff/session");

    expect(seen.map((s) => [s.method, s.csrf])).toEqual([["GET", null], ["POST", "1"], ["DELETE", "1"], ["GET", null]]);
    expect(seen.every((s) => s.auth === null)).toBe(true);
  });

  it("reaches the session route at /bff/session, not under /api", async () => {
    const lab = createBffClient({ origin });
    responses = [reply(401, { title: "session.required", status: 401 })];

    await lab.bff.GET("/bff/session");

    expect(seen[0]?.url).toBe("https://app.example.com/bff/session");
  });

  it("signs the session out only for the stable code session.expired, not for any 401", async () => {
    const onSessionExpired = vi.fn();
    const lab = createBffClient({ origin, onSessionExpired });
    responses = [reply(401, { title: "identity.invalid_credentials", status: 401 }), reply(401, { title: "session.expired", status: 401 }), reply(403, { title: "csrf.rejected", status: 403 })];

    await lab.bff.POST("/bff/session", { body: { email: "a@b.c", password: "x" } });
    expect(onSessionExpired).not.toHaveBeenCalled();
    const expired = await lab.accounts.GET("/accounts", { params: { header: {} } });
    expect(onSessionExpired).toHaveBeenCalledTimes(1);
    expect(expired.response.status).toBe(401);
    await lab.accounts.GET("/accounts", { params: { header: {} } });
    expect(onSessionExpired).toHaveBeenCalledTimes(1);
  });

  it("has no refresh callback to call: a 401 is reported once and the request is not repeated", async () => {
    const lab = createBffClient({ origin });
    responses = [reply(401, { title: "session.expired", status: 401 }), reply(200, [])];

    const result = await lab.accounts.GET("/accounts", { params: { header: {} } });

    expect(result.response.status).toBe(401);
    expect(seen.length).toBe(1);
  });

  it("lets the caller add headers such as Origin where no browser does", async () => {
    const lab = createBffClient({ origin, headers: { Origin: "http://localhost:5173" } });
    responses = [reply(200, [])];

    await lab.accounts.GET("/accounts", { params: { header: {} } });

    expect(seen[0]?.origin).toBe("http://localhost:5173");
  });
});

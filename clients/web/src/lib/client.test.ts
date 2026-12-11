import { createLabClient } from "@lab/api-client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const reply = (status: number, body?: unknown) =>
  new Response(body === undefined ? null : JSON.stringify(body), { status, headers: { "content-type": status >= 400 ? "application/problem+json" : "application/json" } });

let seen: { url: string; method: string; auth: string | null; body: string }[];
let responses: (Response | ((request: Request) => Response))[];

beforeEach(() => {
  seen = [];
  responses = [];
  vi.stubGlobal(
    "fetch",
    vi.fn(async (input: Request | string) => {
      const request = input as Request;
      seen.push({ url: request.url, method: request.method, auth: request.headers.get("Authorization"), body: await request.clone().text() });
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

import type { APIRequestContext, BrowserContext, Page } from "@playwright/test";
import { createCipheriv, hkdfSync, randomBytes, createHmac } from "node:crypto";
import { execFileSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { confirmationToken } from "../src/test/mailbox";

export const ORIGIN = "http://localhost:5173";

export const sameSiteHeaders = { Origin: ORIGIN, "X-Lab-Csrf": "1" };

const verbs = new Set(["get", "post", "put", "patch", "delete", "head", "fetch"]);

export function throughBff(context: APIRequestContext): APIRequestContext {
  return new Proxy(context, {
    get(target, property, receiver) {
      const value = Reflect.get(target, property, receiver);
      if (typeof property === "string" && verbs.has(property) && typeof value === "function") {
        return (url: string, options: { headers?: Record<string, string> } = {}) =>
          (value as (u: string, o: object) => Promise<unknown>).call(target, url, { ...options, headers: { ...sameSiteHeaders, ...options.headers } });
      }
      return typeof value === "function" ? value.bind(target) : value;
    },
  });
}

export interface User {
  email: string;
  password: string;
  customerId: string;
}

export async function registerConfirmed(http: APIRequestContext, email: string, password: string, tenant?: string): Promise<void> {
  await http.post("/api/identity/customers", { data: { email, password, tenant } });
  const confirmed = await http.post("/api/identity/customers/confirm", { data: { token: await confirmationToken(email) } });
  if (confirmed.status() !== 204) throw new Error(`confirming ${email} answered ${confirmed.status()}`);
}

export async function registerAndSignIn(page: Page, prefix = "e2e", locale = "pt-BR", tenant?: string): Promise<User> {
  const email = `${prefix}-${crypto.randomUUID().slice(0, 8)}@example.com`;
  const password = `e2e ${crypto.randomUUID()}`;
  const http = throughBff(page.request);
  await registerConfirmed(http, email, password, tenant);
  const login = await http.post("/bff/session", { data: { email, password } });
  if (login.status() !== 200) throw new Error(`login through the BFF answered ${login.status()}`);
  const profile = (await login.json()) as { customerId: string };
  await page.addInitScript((value) => {
    if (!localStorage.getItem("lab.locale")) localStorage.setItem("lab.locale", value);
  }, locale);
  return { email, password, customerId: profile.customerId };
}

export function setting(name: string): string | undefined {
  if (process.env[name]) return process.env[name];
  try {
    const line = readFileSync(resolve(process.cwd(), "../../.env"), "utf8").split("\n").find((l) => l.startsWith(`${name}=`));
    return line?.slice(name.length + 1).trim();
  } catch {
    return undefined;
  }
}

const b64url = (o: object) => Buffer.from(JSON.stringify(o)).toString("base64url");

export function operatorToken(signingKey: string, tenant = "uk", minutes = 25): string {
  const now = Math.floor(Date.now() / 1000);
  const head = b64url({ alg: "HS256", typ: "JWT" });
  const body = b64url({ sub: "ana", role: "operator", tenant, jti: crypto.randomUUID(), iss: "lab-identity", aud: "lab", iat: now, nbf: now, exp: now + minutes * 60 });
  return `${head}.${body}.${createHmac("sha256", signingKey).update(`${head}.${body}`).digest("base64url")}`;
}

export async function restockAsStaff(http: APIRequestContext, sku: string, available: number): Promise<void> {
  const signingKey = setting("AUTH_SIGNING_KEY");
  if (!signingKey) throw new Error("AUTH_SIGNING_KEY is needed to restock as staff (it is in .env)");
  const port = setting("INVENTORY_PORT") ?? "5082";
  const set = await http.put(`http://localhost:${port}/stock/${encodeURIComponent(sku)}`, {
    headers: { Authorization: `Bearer ${operatorToken(signingKey)}` },
    data: { available },
  });
  if (set.status() !== 200) throw new Error(`restocking ${sku} as staff answered ${set.status()}`);
}

const redisContainer = process.env.BFF_REDIS_CONTAINER ?? "event-sourcing-lab-redis-1";

export async function seedStaffSession(context: BrowserContext, options: { roles: string[]; tenant?: string; email?: string }): Promise<string> {
  const signingKey = setting("AUTH_SIGNING_KEY");
  const sessionKey = setting("BFF_SESSION_KEY");
  if (!signingKey || !sessionKey) throw new Error("AUTH_SIGNING_KEY and BFF_SESSION_KEY are needed to seed a staff session");
  const id = randomBytes(32).toString("base64url");
  const customerId = crypto.randomUUID();
  const tenant = options.tenant ?? "uk";
  const email = options.email ?? "ana@example.com";
  const now = Date.now();
  const token = operatorToken(signingKey, tenant);
  const key = Buffer.from(hkdfSync("sha256", Buffer.from(sessionKey, "utf8"), Buffer.alloc(0), Buffer.from("lab-bff-session-v1"), 32));
  const nonce = randomBytes(12);
  const cipher = createCipheriv("aes-256-gcm", key, nonce, { authTagLength: 16 });
  cipher.setAAD(Buffer.from(id, "utf8"));
  const body = Buffer.concat([cipher.update(JSON.stringify({ accessToken: token, refreshToken: "seeded-no-refresh", email }), "utf8"), cipher.final()]);
  const sealed = Buffer.concat([nonce, cipher.getAuthTag(), body]).toString("base64");
  const open = JSON.stringify({
    customerId,
    tenantId: tenant,
    roles: options.roles,
    accessExpiresAt: new Date(now + 25 * 60_000).toISOString(),
    createdAt: new Date(now).toISOString(),
    expiresAt: new Date(now + 8 * 3_600_000).toISOString(),
  });
  execFileSync("docker", ["exec", redisContainer, "redis-cli", "HSET", `lab:bff:session:${id}`, "open", open, "sealed", sealed, "seen", String(now), "v", "1"], { stdio: "pipe" });
  execFileSync("docker", ["exec", redisContainer, "redis-cli", "PEXPIRE", `lab:bff:session:${id}`, String(8 * 3_600_000)], { stdio: "pipe" });
  const cookieName = setting("BFF_SECURE_COOKIES") === "true" ? "__Host-lab_session" : "lab_session";
  await context.addCookies([{ name: cookieName, value: id, url: ORIGIN, httpOnly: true, sameSite: "Strict" }]);
  return id;
}

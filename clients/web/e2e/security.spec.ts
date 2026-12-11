import { expect, test as base, type Page } from "@playwright/test";
import { throughBff } from "./bff";

const isService = (url: string) => /^http:\/\/localhost:(50\d\d|5173\/api\/)/.test(url);
const payload = "<img/src=x/onerror=window.__xss=1>";

if (process.env.SECURITY_BASE_URL) base.use({ baseURL: process.env.SECURITY_BASE_URL });

type User = { email: string; password: string; customerId: string };

const test = base.extend<{ user: User }>({
  request: async ({ page }, use) => use(throughBff(page.request)),
  user: async ({ page }, use) => {
    await page.addInitScript(() => {
      if (!localStorage.getItem("lab.locale")) localStorage.setItem("lab.locale", "pt-BR");
    });
    const email = `sec-${crypto.randomUUID().slice(0, 8)}@example.com`;
    const password = `sec ${crypto.randomUUID()}`;
    await throughBff(page.request).post("/api/identity/customers", { data: { email, password } });
    await use({ email, password, customerId: "" });
  },
});

async function inject(page: Page, user: User): Promise<User> {
  const login = await throughBff(page.request).post("/bff/session", { data: { email: user.email, password: user.password } });
  expect(login.status()).toBe(200);
  user.customerId = (await login.json()).customerId as string;
  return user;
}

async function watchCsp(page: Page) {
  await page.addInitScript(() => {
    const w = window as unknown as { __csp: string[]; __xss?: number };
    w.__csp = [];
    document.addEventListener("securitypolicyviolation", (e) => w.__csp.push(`${e.violatedDirective} ${e.blockedURI}`));
  });
  const consoleCsp: string[] = [];
  page.on("console", (m) => {
    if (/content security policy|trusted type/i.test(m.text())) consoleCsp.push(m.text());
  });
  return {
    async problems(): Promise<string[]> {
      const events = await page.evaluate(() => (window as unknown as { __csp: string[] }).__csp);
      return [...events, ...consoleCsp];
    },
  };
}

const routes = ["/", "/#/transfers", "/#/orders", "/#/stock", "/#/privacy", "/#/workshop", "/#/operations", "/#/security", "/#/accounts/0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4b3a"];

test("the document is served with a strict CSP and the hardening headers", async ({ request }) => {
  const response = await request.get("/");
  const h = response.headers();
  const csp = h["content-security-policy"] ?? "";
  for (const directive of ["default-src 'self'", "object-src 'none'", "base-uri 'none'", "form-action 'self'", "frame-ancestors 'none'", "frame-src 'none'"]) expect(csp, directive).toContain(directive);
  const script = csp.match(/script-src [^;]*/)![0];
  expect(script).not.toMatch(/unsafe-inline|unsafe-eval|\*|https?:/);
  expect(csp).not.toMatch(/unsafe-eval/);
  expect(csp.match(/connect-src [^;]*/)![0]).not.toContain("*");
  expect(h["x-content-type-options"]).toBe("nosniff");
  expect(h["x-frame-options"]).toBe("DENY");
  expect(h["referrer-policy"]).toBe("no-referrer");
  expect(h["permissions-policy"]).toContain("camera=()");
  expect(h["cross-origin-opener-policy"]).toBe("same-origin");
  expect(h["cross-origin-resource-policy"]).toBe("same-origin");
});

test("no route violates the CSP, signed out or signed in", async ({ page, user }) => {
  const csp = await watchCsp(page);
  await page.goto("/");
  await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();
  expect(await csp.problems(), "sign in").toEqual([]);

  await inject(page, user);
  for (const route of routes) {
    await page.goto(route);
    await page.reload();
    await expect(page.locator("main h1").first()).toBeVisible();
    expect(await csp.problems(), route).toEqual([]);
  }
});

test("the page cannot run inline script injected into it", async ({ page, user }) => {
  const csp = await watchCsp(page);
  await inject(page, user);
  await page.goto("/");
  await expect(page.locator("main h1").first()).toBeVisible();
  const ran = await page.evaluate(() => {
    const s = document.createElement("script");
    s.textContent = "window.__injected = 1";
    document.body.append(s);
    return (window as unknown as { __injected?: number }).__injected === 1;
  });
  expect(ran).toBe(false);
  await page.evaluate(() => {
    setTimeout("window.__evaled = 1", 0);
  });
  await page.waitForTimeout(200);
  expect(await page.evaluate(() => (window as unknown as { __evaled?: number }).__evaled)).toBeUndefined();
  expect((await csp.problems()).length).toBeGreaterThan(0);
});

test("no token exists in the page: not in a URL, storage, a cookie it can read, a log or a request header, and the session cookie cannot be read by script", async ({ page, user }) => {
  const logs: string[] = [];
  const urls: string[] = [];
  const authorized: string[] = [];
  page.on("console", (m) => logs.push(m.text()));
  page.on("request", (r) => {
    urls.push(r.url());
    if (r.headers().authorization) authorized.push(r.url());
  });
  await page.goto("/");
  await page.getByLabel("E-mail").fill(user.email);
  await page.getByLabel("Senha").fill(user.password);
  await page.getByRole("button", { name: "Entrar" }).click();
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();

  const live = await page.evaluate(() => ({ href: location.href, local: JSON.stringify({ ...localStorage }), session: JSON.stringify({ ...sessionStorage }), cookie: document.cookie }));
  expect(live.href).not.toMatch(/token|access|password/i);
  expect(live.local).not.toMatch(/eyJ/);
  expect(live.session).not.toMatch(/eyJ/);
  expect(live.cookie, "the session cookie is HttpOnly, so script sees nothing").toBe("");

  await page.reload();
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
  await page.getByRole("button", { name: /^Menu de / }).click();
  await page.getByRole("menuitem", { name: "Sair" }).click();
  await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();
  expect(await page.evaluate(() => JSON.stringify({ ...sessionStorage, ...localStorage }))).not.toMatch(/eyJ/);

  expect(authorized, "no request from the page carries an Authorization header").toEqual([]);
  for (const secret of [user.password]) {
    expect(logs.join("\n")).not.toContain(secret);
    expect(urls.join("\n")).not.toContain(secret);
    expect(urls.join("\n")).not.toContain(encodeURIComponent(secret));
  }
});

test("the sign in form uses the right autocomplete hints and clears the password after a failure", async ({ page, user }) => {
  await page.goto("/");
  await expect(page.getByLabel("E-mail")).toHaveAttribute("autocomplete", "username");
  await expect(page.getByLabel("Senha")).toHaveAttribute("type", "password");
  await expect(page.getByLabel("Senha")).toHaveAttribute("autocomplete", "current-password");
  await page.getByLabel("E-mail").fill(user.email);
  await page.getByLabel("Senha").fill("senha errada errada");
  await page.getByRole("button", { name: "Entrar" }).click();
  await expect(page.getByRole("alert")).toBeVisible();
  await expect(page.getByLabel("Senha")).toHaveValue("");
  expect(page.url()).not.toContain("senha");
});

test("an idle session is signed out, flagged, revoked on the server, and survives no reload", async ({ page, user, playwright }) => {
  await page.clock.install();
  await inject(page, user);
  const cookie = (await page.context().cookies()).find((c) => c.name.endsWith("lab_session"))!;
  await page.goto("/");
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
  await page.clock.fastForward("16:00");
  await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();
  const state = await page.evaluate(() => ({ session: sessionStorage.getItem("lab.session"), ended: sessionStorage.getItem("lab.session.ended") }));
  expect(state.session).toBeNull();
  expect(state.ended).toBe("idle");
  await page.reload();
  await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();
  const replay = await playwright.request.newContext({ baseURL: "http://localhost:5173", extraHTTPHeaders: { Origin: "http://localhost:5173", Cookie: `${cookie.name}=${cookie.value}` } });
  expect((await replay.get("/bff/session")).status(), "the idle sign out also ended the session on the server").toBe(401);
  await replay.dispose();
});

test("activity keeps a session alive past the idle window, with a keepalive request about every four minutes", async ({ page, user }) => {
  await page.clock.install();
  await inject(page, user);
  const probes: number[] = [];
  page.on("request", (r) => {
    if (r.method() === "GET" && new URL(r.url()).pathname === "/bff/session") probes.push(Date.now());
  });
  await page.goto("/");
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
  const startup = probes.length;
  await page.clock.fastForward("10:00");
  await page.keyboard.press("Shift");
  await page.clock.fastForward("10:00");
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
  expect(probes.length - startup, "an active person keeps the server idle timer fresh").toBeGreaterThanOrEqual(1);
});

test("a session cookie the server does not know is refused on load, and signs nobody in", async ({ page, user }) => {
  await page.context().addCookies([{ name: "lab_session", value: "A".repeat(43), url: "http://localhost:5173", httpOnly: true, sameSite: "Strict" }]);
  await page.goto("/");
  await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();
  void user;
});

test("reloading keeps the person signed in, because the page asks the BFF who the cookie belongs to", async ({ page, user }) => {
  await inject(page, user);
  await page.goto("/");
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
  await page.reload();
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Entrar" })).toHaveCount(0);
});

test("a 401 session.expired from the BFF ends the session and shows the expired notice", async ({ page, user }) => {
  await inject(page, user);
  await page.route("**/api/accounts/**", (route) => route.fulfill({ status: 401, contentType: "application/problem+json", body: JSON.stringify({ title: "session.expired", status: 401 }) }));
  await page.goto("/");
  await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();
  await expect(page.getByRole("status").filter({ hasText: "Sua sessão expirou" })).toBeVisible();
});

test("malicious ids in the hash never reach a service", async ({ page, user }) => {
  const calls: string[] = [];
  page.on("request", (r) => {
    if (/\/api\//.test(r.url())) calls.push(r.url());
  });
  await inject(page, user);
  const evil = [
    "/#/accounts/..%2F..%2Fadmin",
    "/#/accounts/../../admin/projections/x/rebuild",
    "/#/accounts/<script>alert(1)</script>",
    "/#/accounts/0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4b3a%2F..%2Fadmin",
    "/#/accounts/0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4b3a?x=1",
    "/#/orders/' OR 1=1 --",
    "/#/transfers/%00",
    "/#/accounts/javascript:alert(1)",
  ];
  for (const route of evil) {
    await page.goto("/");
    await expect(page.locator("main h1").first()).toBeVisible();
    calls.length = 0;
    await page.evaluate((hash) => {
      location.hash = hash;
    }, route.replace(/^\/#/, ""));
    await page.waitForTimeout(400);
    await expect(page.locator("main h1").first()).toBeVisible();
    const bad = calls.filter((u) => /admin|script|OR%201|%00|javascript|\.\./i.test(u));
    expect(bad, route).toEqual([]);
    expect(await page.evaluate(() => (window as unknown as { __xss?: number }).__xss), route).toBeUndefined();
  }
});

test("markup in an e-mail is refused by the server and never becomes elements in the form", async ({ page, request }) => {
  const email = `${payload}${crypto.randomUUID().slice(0, 6)}@example.com`;
  const created = await request.post("/api/identity/customers", { data: { email, password: `sec ${crypto.randomUUID()}` } });
  expect(created.status()).toBe(422);
  const problems: string[] = [];
  page.on("pageerror", (e) => problems.push(e.message));
  await page.addInitScript(() => localStorage.setItem("lab.locale", "pt-BR"));
  await page.goto("/");
  await page.getByLabel("E-mail").fill(email);
  await page.getByLabel("Senha").fill("qualquer senha longa 123");
  await page.getByRole("button", { name: "Entrar" }).click();
  await page.waitForTimeout(500);
  expect(await page.locator("img[src='x']").count()).toBe(0);
  expect(await page.evaluate(() => (window as unknown as { __xss?: number }).__xss)).toBeUndefined();
  expect(problems).toEqual([]);
});

test("markup typed in a field and markup in a server error render as text", async ({ page, user }) => {
  await inject(page, user);
  await page.route("**/api/accounts/accounts/*/ledger", (route) =>
    route.fulfill({ status: 500, contentType: "application/problem+json", body: JSON.stringify({ title: payload, detail: `<script>window.__xss=1</script>${payload}` }) }),
  );
  await page.goto("/#/orders");
  await page.getByLabel("SKU").fill(`${payload}SKU`);
  await page.getByRole("button", { name: "Repor estoque (10)" }).click();
  await page.waitForTimeout(500);
  expect(await page.locator("img[src='x']").count()).toBe(0);

  await page.goto("/#/accounts/0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4b3a");
  await page.waitForTimeout(800);
  const html = await page.content();
  expect(html).not.toContain("<img src=\"x\"");
  expect(await page.locator("img[src='x']").count()).toBe(0);
  expect(await page.locator("body").innerText()).not.toContain("window.__xss");
  expect(await page.evaluate(() => (window as unknown as { __xss?: number }).__xss)).toBeUndefined();
});

test("a service path that would be altered by a hostile id is refused before it leaves the browser", async ({ page, user }) => {
  const calls: string[] = [];
  page.on("request", (r) => calls.push(r.url()));
  await inject(page, user);
  await page.goto("/#/orders");
  await page.getByLabel("SKU").fill("../../admin/x");
  await page.getByRole("button", { name: "Repor estoque (10)" }).click();
  await page.waitForTimeout(500);
  expect(calls.filter((u) => isService(u) && u.includes("admin"))).toEqual([]);
  expect(calls.filter((u) => isService(u) && u.includes("/stock/"))).toEqual([]);
});

test("poisoned local storage is ignored", async ({ page, user }) => {
  await inject(page, user);
  await page.addInitScript(
    ({ customerId }) => {
      localStorage.setItem(`lab.accounts.${customerId}`, JSON.stringify([{ id: "<img src=x onerror=window.__xss=1>" }, { id: "../../admin" }, { id: 5 }, null, { id: "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4b3a", openedAt: "junk" }]));
      localStorage.setItem("lab.customer", "../../etc/passwd");
      localStorage.setItem("lab.lastOrder", "<script>1</script>");
      localStorage.setItem("lab.locale", "../../en");
      localStorage.setItem("lab.engineering", "{\"x\":1}");
    },
    { customerId: user.customerId },
  );
  const calls: string[] = [];
  page.on("request", (r) => calls.push(r.url()));
  await page.goto("/");
  await expect(page.locator("main h1").first()).toBeVisible();
  await page.waitForTimeout(500);
  expect(calls.filter((u) => isService(u) && /admin|passwd|script/i.test(u))).toEqual([]);
  expect(await page.locator("img[src='x']").count()).toBe(0);
  expect(await page.evaluate(() => (window as unknown as { __xss?: number }).__xss)).toBeUndefined();
  await page.goto("/#/privacy");
  await expect(page.getByLabel(/Identificador do cliente|Customer id/i)).not.toHaveValue("../../etc/passwd");
  await expect(page.getByLabel(/Identificador do pedido|Order id/i)).toHaveValue("");
});

test("every link that opens a new tab is isolated from this page", async ({ page, user }) => {
  await inject(page, user);
  await page.goto("/");
  await expect(page.locator("main h1").first()).toBeVisible();
  const links = await page.$$eval("a[target=_blank]", (as) => as.map((a) => ({ href: (a as HTMLAnchorElement).href, rel: a.getAttribute("rel") ?? "" })));
  for (const link of links) {
    expect(link.rel, link.href).toMatch(/noopener|noreferrer/);
    expect(link.href).toMatch(/^https?:/);
  }
});

test("the session cookie carries the right flags, script cannot see it, and no cross origin frame can embed the page", async ({ page, user, request }) => {
  await inject(page, user);
  await page.goto("/");
  await expect(page.locator("main h1").first()).toBeVisible();
  expect(await page.evaluate(() => document.cookie)).toBe("");
  const cookies = (await page.context().cookies()).filter((c) => c.name.endsWith("lab_session"));
  expect(cookies).toHaveLength(1);
  const [cookie] = cookies;
  expect(cookie).toMatchObject({ httpOnly: true, sameSite: "Strict", path: "/", expires: -1 });
  expect(cookie!.domain, "no Domain attribute, so the cookie is host-only").toBe("localhost");
  expect(cookie!.value).toMatch(/^[A-Za-z0-9_-]{43}$/);
  expect((await request.get("/")).headers()["content-security-policy"]).toContain("frame-ancestors 'none'");
});

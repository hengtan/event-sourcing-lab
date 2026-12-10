import { expect, test as base, type APIRequestContext, type Page } from "@playwright/test";

const identity = "http://localhost:5088";
const accounts = "http://localhost:5080";
const isService = (url: string) => /^http:\/\/localhost:50\d\d\//.test(url);
const payload = "<img/src=x/onerror=window.__xss=1>";

if (process.env.SECURITY_BASE_URL) base.use({ baseURL: process.env.SECURITY_BASE_URL });

const test = base.extend<{ user: { email: string; password: string; token: string; customerId: string } }>({
  user: async ({ page, request }, use) => {
    await page.addInitScript(() => {
      if (!localStorage.getItem("lab.locale")) localStorage.setItem("lab.locale", "pt-BR");
    });
    const email = `sec-${crypto.randomUUID().slice(0, 8)}@example.com`;
    const password = `sec ${crypto.randomUUID()}`;
    await use(await register(request, email, password));
  },
});

async function register(request: APIRequestContext, email: string, password: string) {
  await request.post(`${identity}/customers`, { data: { email, password } });
  const login = await (await request.post(`${identity}/sessions`, { data: { email, password } })).json();
  return { email, password, token: login.accessToken as string, customerId: login.customerId as string };
}

async function inject(page: Page, user: { email: string; token: string; customerId: string }, minutes = 25) {
  const session = { token: user.token, customerId: user.customerId, email: user.email, expiresAt: Date.now() + minutes * 60_000 };
  await page.addInitScript((value) => {
    if (!sessionStorage.getItem("lab.session") && !sessionStorage.getItem("lab.session.ended")) sessionStorage.setItem("lab.session", JSON.stringify(value));
    if (!localStorage.getItem("lab.locale")) localStorage.setItem("lab.locale", "pt-BR");
  }, session);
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

test("the token never reaches a URL, local storage, or a log, and storage holds it only while the page goes away", async ({ page, user }) => {
  const logs: string[] = [];
  const urls: string[] = [];
  page.on("console", (m) => logs.push(m.text()));
  page.on("request", (r) => urls.push(r.url()));
  await page.goto("/");
  await page.getByLabel("E-mail").fill(user.email);
  await page.getByLabel("Senha").fill(user.password);
  await page.getByRole("button", { name: "Entrar" }).click();
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();

  const live = await page.evaluate(() => ({ href: location.href, local: JSON.stringify({ ...localStorage }), session: JSON.stringify({ ...sessionStorage }), cookie: document.cookie }));
  expect(live.href).not.toContain(user.token.slice(0, 20));
  expect(live.href).not.toMatch(/token|access|password/i);
  expect(live.local).not.toMatch(/eyJ/);
  expect(live.session).not.toContain("lab.session\"");
  expect(live.session).not.toMatch(/eyJ/);
  expect(live.cookie).toBe("");

  await page.reload();
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
  const afterReload = await page.evaluate(() => JSON.stringify({ ...sessionStorage }));
  expect(afterReload).not.toMatch(/eyJ/);

  await page.getByRole("button", { name: /^Menu de / }).click();
  await page.getByRole("menuitem", { name: "Sair" }).click();
  await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();
  expect(await page.evaluate(() => JSON.stringify({ ...sessionStorage, ...localStorage }))).not.toMatch(/eyJ/);

  const secrets = [user.token, user.password];
  for (const secret of secrets) {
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

test("an idle session is signed out, flagged, and keeps no token", async ({ page, user }) => {
  await page.clock.install();
  await inject(page, user);
  await page.goto("/");
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
  await page.clock.fastForward("16:00");
  await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();
  const state = await page.evaluate(() => ({ session: sessionStorage.getItem("lab.session"), ended: sessionStorage.getItem("lab.session.ended") }));
  expect(state.session).toBeNull();
  expect(state.ended).toBe("idle");
  await page.reload();
  await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();
});

test("activity keeps a session alive past the idle window", async ({ page, user }) => {
  await page.clock.install();
  await inject(page, user, 60);
  await page.goto("/");
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
  await page.clock.fastForward("10:00");
  await page.keyboard.press("Shift");
  await page.clock.fastForward("10:00");
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
});

test("a session past its expiry is refused on load", async ({ page, user }) => {
  await inject(page, user, -1);
  await page.goto("/");
  await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();
});

test("a 401 from any service ends the session and removes the token", async ({ page, user }) => {
  await inject(page, user);
  await page.route(`${accounts}/**`, (route) => route.fulfill({ status: 401, contentType: "application/problem+json", body: JSON.stringify({ title: "auth.unauthorized" }) }));
  await page.goto("/");
  await expect(page.getByRole("heading", { name: "Entrar" })).toBeVisible();
  expect(await page.evaluate(() => sessionStorage.getItem("lab.session"))).toBeNull();
});

test("malicious ids in the hash never reach a service", async ({ page, user }) => {
  const calls: string[] = [];
  page.on("request", (r) => {
    if (/localhost:50\d\d/.test(r.url())) calls.push(r.url());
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

test("markup in an e-mail renders as text and never as elements", async ({ page, request, user: _ }) => {
  const email = `${payload}${crypto.randomUUID().slice(0, 6)}@example.com`;
  const password = `sec ${crypto.randomUUID()}`;
  await register(request, email, password);
  const problems: string[] = [];
  page.on("pageerror", (e) => problems.push(e.message));
  await page.goto("/");
  await page.getByLabel("E-mail").fill(email);
  await page.getByLabel("Senha").fill(password);
  await page.getByRole("button", { name: "Entrar" }).click();
  await expect(page.getByRole("button", { name: /^Menu de / })).toBeVisible();
  await page.goto("/#/security");
  await expect(page.getByRole("heading", { name: "Sua conta" })).toBeVisible();
  await page.waitForTimeout(500);
  expect(await page.locator("img[src='x']").count()).toBe(0);
  expect(await page.evaluate(() => (window as unknown as { __xss?: number }).__xss)).toBeUndefined();
  const label = await page.getByRole("button", { name: /^Menu de / }).getAttribute("aria-label");
  expect(label).toContain(payload);
  expect(problems).toEqual([]);
});

test("markup typed in a field and markup in a server error render as text", async ({ page, user }) => {
  await inject(page, user);
  await page.route(`${accounts}/accounts/*/ledger`, (route) =>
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
  await inject(page, user);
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

test("nothing in the page tries to read or write cookies, and no cross origin frame can embed it", async ({ page, user, request }) => {
  await inject(page, user);
  await page.goto("/");
  await expect(page.locator("main h1").first()).toBeVisible();
  expect(await page.evaluate(() => document.cookie)).toBe("");
  expect((await request.get("/")).headers()["content-security-policy"]).toContain("frame-ancestors 'none'");
});

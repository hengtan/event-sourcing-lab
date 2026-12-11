import { confirmationToken } from "./mailbox.js";
import { createBffClient, errorCode, newIdempotencyKey, openAccountStream, type AccountChanged, type StreamEnd } from "./index.js";

const BFF = process.env.BFF_URL ?? "http://localhost:5094";
const ORIGIN = process.env.FRONT_ORIGIN ?? "http://localhost:5173";
const COOKIE = process.env.BFF_COOKIE_NAME ?? "lab_session";

function expect(condition: boolean, message: string): asserts condition {
  if (!condition) throw new Error(`bff smoke failed: ${message}`);
}

class Jar {
  readonly cookies = new Map<string, string>();
  readonly flags: string[] = [];

  fetch: typeof fetch = async (input, init) => {
    const request = new Request(input, init);
    if (this.cookies.size > 0) request.headers.set("Cookie", [...this.cookies].map(([k, v]) => `${k}=${v}`).join("; "));
    const response = await fetch(request);
    for (const line of response.headers.getSetCookie()) {
      const [pair = "", ...attributes] = line.split(";").map((part) => part.trim());
      const at = pair.indexOf("=");
      const name = pair.slice(0, at);
      const value = pair.slice(at + 1);
      const gone = attributes.some((a) => /^max-age=0$/i.test(a)) || value === "";
      if (gone) this.cookies.delete(name);
      else this.cookies.set(name, value);
      this.flags.push(`${name}:${attributes.join(";").toLowerCase()}`);
    }
    return response;
  };
}

const status = async (url: string, init: RequestInit, jar: Jar): Promise<{ status: number; body: string }> => {
  const response = await jar.fetch(url, init);
  return { status: response.status, body: await response.text() };
};

const eventually = async <T>(what: string, read: () => Promise<T | undefined>, seconds = 20): Promise<T> => {
  const until = Date.now() + seconds * 1000;
  for (;;) {
    const value = await read();
    if (value !== undefined) return value;
    if (Date.now() > until) throw new Error(`bff smoke timed out waiting for ${what}`);
    await new Promise((r) => setTimeout(r, 300));
  }
};

export async function bffSmoke(covered: Map<string, number>, options: { refreshWaitSeconds?: number } = {}): Promise<void> {
  const jar = new Jar();
  const expired: string[] = [];
  const lab = createBffClient({ origin: BFF, fetch: jar.fetch, headers: { Origin: ORIGIN }, onSessionExpired: () => expired.push("expired") });
  const email = `bff-${crypto.randomUUID().slice(0, 8)}@example.com`;
  const password = `bff ${crypto.randomUUID()}`;

  const registered = await lab.identity.POST("/customers", { body: { email, password } });
  expect(registered.response.status === 202, "registering through the proxy needs no session");
  const confirmed = await lab.identity.POST("/customers/confirm", { body: { token: await confirmationToken(email) } });
  expect(confirmed.response.status === 204, "confirming through the proxy needs no session");

  const wrong = await lab.bff.POST("/bff/session", { body: { email, password: `${password}x` } });
  expect(wrong.response.status === 401 && jar.cookies.size === 0, "a wrong password is a 401 and sets no cookie");

  const login = await lab.bff.POST("/bff/session", { body: { email, password } });
  covered.set("bffLogin", login.response.status);
  expect(login.response.status === 200 && !!login.data?.customerId, "login through the BFF answers the profile");
  const raw = JSON.stringify(login.data);
  expect(!/token|eyJ/i.test(raw), "the login body carries no token");
  const cookie = jar.flags.find((f) => f.startsWith(`${COOKIE}:`)) ?? "";
  expect(cookie.includes("httponly") && cookie.includes("samesite=strict") && cookie.includes("path=/") && !cookie.includes("domain"), `the session cookie is HttpOnly, SameSite=Strict, Path=/ and has no Domain (${cookie})`);
  expect(jar.cookies.has(COOKIE), "the browser would now hold the session cookie");

  const read = await lab.bff.GET("/bff/session");
  covered.set("bffGetSession", read.response.status);
  expect(read.response.status === 200 && read.data?.customerId === login.data!.customerId, "GET /bff/session reads the session back");

  const holderId = login.data!.customerId;
  const opened = await lab.accounts.POST("/accounts", { params: { header: { "Idempotency-Key": newIdempotencyKey() } }, body: { holderId, currency: "BRL" } });
  expect(opened.response.status === 201 && !!opened.data?.accountId, "a proxied write works with the cookie alone");
  const id = opened.data!.accountId;
  const listed = await lab.accounts.GET("/accounts", { params: { header: {} } });
  expect(listed.response.status === 200, "a proxied read works with the cookie alone");

  const depositUrl = `${BFF}/api/accounts/accounts/${id}/deposits`;
  const body = JSON.stringify({ amount: 5 });
  const base = { method: "POST", body, headers: { "Content-Type": "application/json", Origin: ORIGIN, "Idempotency-Key": crypto.randomUUID() } };
  const noCsrf = await status(depositUrl, base, jar);
  expect(noCsrf.status === 403 && noCsrf.body.includes("csrf.rejected"), "a write without X-Lab-Csrf is a 403 csrf.rejected");
  const foreign = await status(depositUrl, { ...base, headers: { ...base.headers, "X-Lab-Csrf": "1", Origin: "http://evil.example" } }, jar);
  expect(foreign.status === 403 && foreign.body.includes("csrf.rejected"), "a write from a foreign Origin is a 403 csrf.rejected");
  const noOrigin = await status(depositUrl, { ...base, headers: { "Content-Type": "application/json", "X-Lab-Csrf": "1", "Idempotency-Key": crypto.randomUUID() } }, jar);
  expect(noOrigin.status === 403, "a write with neither Origin nor Referer is a 403");
  const balance = await lab.accounts.GET("/accounts/{id}/ledger", { params: { path: { id }, header: {} } });
  expect(balance.data?.balance === 0, "none of the refused writes changed the balance");

  const streamed: AccountChanged[] = [];
  const stream = openAccountStream(`${BFF}/api/accounts`, id, { credentials: "same-origin", fetch: jar.fetch, headers: { Origin: ORIGIN } }, { onChange: (c) => streamed.push(c) });
  await eventually("the first event of the stream", async () => streamed[0]);
  const deposit = await lab.accounts.POST("/accounts/{id}/deposits", { params: { path: { id }, header: { "Idempotency-Key": newIdempotencyKey() } }, body: { amount: 7 } });
  expect(deposit.data?.balance === 7, "the deposit that feeds the stream");
  await eventually("the balance event over the BFF stream", async () => streamed.find((e) => e.balance === 7));
  stream.close();
  expect(((await stream.done) as StreamEnd).reason === "closed", "the stream through the BFF closes cleanly");
  covered.set("streamAccountBff", 200);

  if (options.refreshWaitSeconds) {
    await new Promise((r) => setTimeout(r, options.refreshWaitSeconds! * 1000));
    const still = await lab.accounts.GET("/accounts/{id}/ledger", { params: { path: { id }, header: {} } });
    expect(still.response.status === 200 && still.data?.balance === 7, "the session survives the access token lifetime, so the refresh was transparent");
    covered.set("bffRefresh", 200);
  }

  const stolen = new Map(jar.cookies);
  const out = await lab.bff.DELETE("/bff/session");
  covered.set("bffLogout", out.response.status);
  expect(out.response.status === 204 && !jar.cookies.has(COOKIE), "logout answers 204 and clears the cookie");
  const replay = new Jar();
  for (const [k, v] of stolen) replay.cookies.set(k, v);
  const replayed = await status(`${BFF}/api/accounts/accounts`, { headers: { Origin: ORIGIN } }, replay);
  expect(replayed.status === 401 && replayed.body.includes("session.expired"), "replaying the cookie after logout is a 401");
  const noCookie = await lab.bff.GET("/bff/session");
  expect(noCookie.response.status === 401 && errorCode(noCookie.error) !== undefined, "GET /bff/session without a session is a 401 problem");
  const closed = await openAccountStream(`${BFF}/api/accounts`, id, { credentials: "same-origin", fetch: jar.fetch, headers: { Origin: ORIGIN } }, { onChange: () => undefined }).done;
  expect(closed.reason === "unauthorized", "a stream without a session is refused");
}

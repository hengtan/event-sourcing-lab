#!/usr/bin/env node
import { writeFileSync } from "node:fs";
import { performance } from "node:perf_hooks";

const env = (name, fallback) => process.env[name] ?? fallback;
const bff = env("BFF_URL", "http://localhost:5094").replace(/\/$/, "");
const origin = env("FRONT_ORIGIN", "http://localhost:5173");
const mailpit = env("MAILPIT_URL", "http://localhost:8025").replace(/\/$/, "");
const streams = Number(env("SSE_STREAMS", "50"));
const perCustomer = Number(env("SSE_STREAMS_PER_CUSTOMER", "5"));
const deposits = Number(env("SSE_DEPOSITS", "20"));
const intervalMs = Number(env("SSE_DEPOSIT_INTERVAL_MS", "250"));
const settleSeconds = Number(env("SSE_SETTLE_SECONDS", "10"));
const out = env("LOAD_OUT", "");
const label = env("LOAD_LABEL", "sse");

const percentile = (sorted, p) => (sorted.length === 0 ? null : sorted[Math.min(sorted.length - 1, Math.ceil((p / 100) * sorted.length) - 1)]);
const round = (n) => (n === null ? null : Math.round(n * 100) / 100);
const summary = (values) => {
  const sorted = values.slice().sort((a, b) => a - b);
  return { count: sorted.length, p50ms: round(percentile(sorted, 50)), p95ms: round(percentile(sorted, 95)), p99ms: round(percentile(sorted, 99)), maxMs: round(sorted.at(-1) ?? null) };
};
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

class Session {
  cookies = new Map();

  async fetch(path, init = {}) {
    const headers = new Headers(init.headers);
    headers.set("Origin", origin);
    if ((init.method ?? "GET") !== "GET") headers.set("X-Lab-Csrf", "1");
    if (this.cookies.size > 0) headers.set("Cookie", [...this.cookies].map(([k, v]) => `${k}=${v}`).join("; "));
    const response = await fetch(`${bff}${path}`, { ...init, headers });
    for (const line of response.headers.getSetCookie()) {
      const [pair = ""] = line.split(";");
      const at = pair.indexOf("=");
      const name = pair.slice(0, at).trim();
      const value = pair.slice(at + 1).trim();
      if (value === "") this.cookies.delete(name);
      else this.cookies.set(name, value);
    }
    return response;
  }

  async json(path, init = {}) {
    const response = await this.fetch(path, init);
    const body = response.status === 204 ? undefined : await response.json().catch(() => undefined);
    return { status: response.status, body };
  }

  write(path, body) {
    return this.json(path, {
      method: "POST",
      headers: { "Content-Type": "application/json", "Idempotency-Key": crypto.randomUUID() },
      body: JSON.stringify(body),
    });
  }
}

async function confirmationToken(email) {
  for (let attempt = 0; attempt < 80; attempt++) {
    const listing = await (await fetch(`${mailpit}/api/v1/search?query=${encodeURIComponent(`to:${email}`)}`)).json();
    for (const { ID } of listing.messages ?? []) {
      const message = await (await fetch(`${mailpit}/api/v1/message/${ID}`)).json();
      const found = /[?&]token=([A-Za-z0-9_-]{43})/.exec(message.Text ?? "");
      if (found) return found[1];
    }
    await sleep(250);
  }
  throw new Error(`no confirmation e-mail for ${email}`);
}

async function provision(index) {
  const session = new Session();
  const email = `sse-${crypto.randomUUID().slice(0, 8)}@example.com`;
  const password = `sse ${crypto.randomUUID()}`;
  const json = { "Content-Type": "application/json" };
  const registered = await session.json("/api/identity/customers", { method: "POST", headers: json, body: JSON.stringify({ email, password }) });
  if (registered.status !== 202) throw new Error(`register ${index} answered ${registered.status}`);
  const confirmed = await session.json("/api/identity/customers/confirm", { method: "POST", headers: json, body: JSON.stringify({ token: await confirmationToken(email) }) });
  if (confirmed.status !== 204) throw new Error(`confirm ${index} answered ${confirmed.status}`);
  const login = await session.json("/bff/session", { method: "POST", headers: json, body: JSON.stringify({ email, password }) });
  if (login.status !== 200) throw new Error(`login ${index} answered ${login.status}`);
  const opened = await session.write("/api/accounts/accounts", { holderId: login.body.customerId, currency: "BRL" });
  if (opened.status !== 201) throw new Error(`open account ${index} answered ${opened.status}`);
  return { session, account: opened.body.accountId, sent: new Map() };
}

function openStream(customer, index, received) {
  const controller = new AbortController();
  const state = { index, opened: false, status: 0, frames: 0, ended: null, error: null, revisions: [] };
  const done = (async () => {
    try {
      const response = await customer.session.fetch(`/api/accounts/accounts/${customer.account}/stream`, { headers: { Accept: "text/event-stream" }, signal: controller.signal });
      state.status = response.status;
      if (response.status !== 200 || !response.body) return;
      state.opened = true;
      const decoder = new TextDecoder();
      let buffer = "";
      let first = true;
      for await (const chunk of response.body) {
        const at = performance.now();
        const wall = Date.now();
        buffer += decoder.decode(chunk, { stream: true });
        let cut;
        while ((cut = buffer.indexOf("\n\n")) >= 0) {
          const block = buffer.slice(0, cut);
          buffer = buffer.slice(cut + 2);
          const event = /^event: (.*)$/m.exec(block)?.[1];
          const data = [...block.matchAll(/^data: (.*)$/gm)].map((m) => m[1]).join("\n");
          if (event === "end") state.ended = JSON.parse(data).reason;
          if (event !== "balance") continue;
          state.frames++;
          const payload = JSON.parse(data);
          state.revisions.push(payload.revision);
          if (first) {
            first = false;
            continue;
          }
          received.push({ customer, revision: payload.revision, at, wall, occurredAt: Date.parse(payload.occurredAt) });
        }
      }
    } catch (e) {
      if (e.name !== "AbortError") state.error = String(e.cause?.code ?? e.name);
    }
  })();
  return { state, done, close: () => controller.abort() };
}

const startedAt = new Date().toISOString();
const customerCount = Math.ceil(streams / perCustomer);
process.stderr.write(`provisioning ${customerCount} customers through the BFF at ${bff}\n`);
const customers = [];
for (let i = 0; i < customerCount; i += 8) {
  customers.push(...(await Promise.all(Array.from({ length: Math.min(8, customerCount - i) }, (_, k) => provision(i + k)))));
}

const received = [];
process.stderr.write(`opening ${streams} streams (${perCustomer} per customer)\n`);
const openStarted = performance.now();
const handles = Array.from({ length: streams }, (_, i) => openStream(customers[Math.floor(i / perCustomer)], i, received));
const openDeadline = performance.now() + 30_000;
while (handles.some((h) => !h.state.opened && h.state.status === 0 && !h.state.error) && performance.now() < openDeadline) await sleep(50);
await sleep(500);
const openSeconds = (performance.now() - openStarted) / 1000;
const live = handles.filter((h) => h.state.opened).length;
const refused = handles.filter((h) => !h.state.opened).reduce((acc, h) => ((acc[h.state.status || h.state.error || "pending"] = (acc[h.state.status || h.state.error || "pending"] ?? 0) + 1), acc), {});
process.stderr.write(`  ${live} open, refused ${JSON.stringify(refused)}\n`);

process.stderr.write(`firing ${deposits} deposits per customer, one every ${intervalMs} ms, spread over the interval (${round((customers.length * 1000) / intervalMs)} per second in total)\n`);
const writeLatency = [];
const writeFailures = {};
await Promise.all(
  customers.map(async (customer) => {
    await sleep(Math.random() * intervalMs);
    for (let round = 0; round < deposits; round++) {
      const t0 = performance.now();
      const wall = Date.now();
      try {
        const result = await customer.session.write(`/api/accounts/accounts/${customer.account}/deposits`, { amount: 1 });
        writeLatency.push(performance.now() - t0);
        if (result.status === 200 && typeof result.body?.version === "number") customer.sent.set(result.body.version, { at: t0, wall });
        else writeFailures[result.status] = (writeFailures[result.status] ?? 0) + 1;
      } catch (e) {
        const key = String(e.cause?.code ?? e.name);
        writeFailures[key] = (writeFailures[key] ?? 0) + 1;
      }
      await sleep(Math.max(0, intervalMs - (performance.now() - t0)));
    }
  }),
);

const expectedPerStream = new Map(customers.map((c) => [c, c.sent.size]));
const expected = handles.filter((h) => h.state.opened).reduce((sum, h) => sum + expectedPerStream.get(customers[Math.floor(h.state.index / perCustomer)]), 0);
const settleDeadline = performance.now() + settleSeconds * 1000;
while (received.filter((r) => r.customer.sent.has(r.revision)).length < expected && performance.now() < settleDeadline) await sleep(100);

const endToEnd = [];
const serverSide = [];
let matched = 0;
for (const r of received) {
  const sent = r.customer.sent.get(r.revision);
  if (!sent) continue;
  matched++;
  endToEnd.push(r.at - sent.at);
  serverSide.push(r.wall - r.occurredAt);
}

for (const h of handles) h.close();
await Promise.all(handles.map((h) => h.done));

const report = {
  label,
  note: "local, single machine, Docker, load generator on the same machine; not a capacity claim",
  startedAt,
  node: process.version,
  bff,
  streamsRequested: streams,
  streamsPerCustomer: perCustomer,
  customers: customers.length,
  streamsOpen: live,
  streamsRefused: refused,
  secondsToOpenAll: round(openSeconds),
  depositsPerCustomer: deposits,
  depositIntervalMs: intervalMs,
  depositsPerSecondTarget: round((customers.length * 1000) / intervalMs),
  depositsAccepted: customers.reduce((sum, c) => sum + c.sent.size, 0),
  depositFailures: writeFailures,
  depositRoundTrip: summary(writeLatency),
  framesExpected: expected,
  framesMatched: matched,
  framesMissing: Math.max(0, expected - matched),
  endedEarly: handles.filter((h) => h.state.ended).reduce((acc, h) => ((acc[h.state.ended] = (acc[h.state.ended] ?? 0) + 1), acc), {}),
  streamErrors: handles.filter((h) => h.state.error).reduce((acc, h) => ((acc[h.state.error] = (acc[h.state.error] ?? 0) + 1), acc), {}),
  deliveryFromDepositSent: summary(endToEnd),
  deliveryFromEventTime: summary(serverSide),
};
if (out) writeFileSync(out, `${JSON.stringify(report, null, 2)}\n`);
console.log(JSON.stringify(report, null, 2));

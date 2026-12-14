#!/usr/bin/env node
import { writeFileSync } from "node:fs";
import { performance } from "node:perf_hooks";

const env = (name, fallback) => process.env[name] ?? fallback;
const urls = {
  identity: env("IDENTITY_URL", "http://localhost:5088"),
  accounts: env("ACCOUNTS_URL", "http://localhost:5080"),
  transfers: env("TRANSFERS_URL", "http://localhost:5087"),
};
const steps = env("LOAD_STEPS", "1,4,16,64").split(",").map(Number);
const stepSeconds = Number(env("LOAD_STEP_SECONDS", "10"));
const scenarios = env("LOAD_SCENARIOS", "reads,deposits,transfers").split(",");
const drainSeconds = Number(env("LOAD_DRAIN_SECONDS", "600"));
const pauseSeconds = Number(env("LOAD_PAUSE_SECONDS", "0"));
const out = env("LOAD_OUT", "");
const label = env("LOAD_LABEL", "run");
const transferSteps = env("LOAD_TRANSFER_STEPS", steps.join(",")).split(",").map(Number);
const maxVus = Math.max(...steps, ...transferSteps);

const percentile = (sorted, p) => (sorted.length === 0 ? null : sorted[Math.min(sorted.length - 1, Math.ceil((p / 100) * sorted.length) - 1)]);
const round = (n) => (n === null ? null : Math.round(n * 100) / 100);

async function json(url, init) {
  const response = await fetch(url, init);
  const body = response.status === 204 ? undefined : await response.json().catch(() => undefined);
  return { status: response.status, body };
}

async function confirmationToken(email) {
  const mailpit = env("MAILPIT_URL", "http://localhost:8025").replace(/\/$/, "");
  for (let attempt = 0; attempt < 60; attempt++) {
    const listing = await (await fetch(`${mailpit}/api/v1/search?query=${encodeURIComponent(`to:${email}`)}`)).json();
    for (const { ID } of listing.messages ?? []) {
      const message = await (await fetch(`${mailpit}/api/v1/message/${ID}`)).json();
      const found = /[?&]token=([A-Za-z0-9_-]{43})/.exec(message.Text ?? "");
      if (found) return found[1];
    }
    await new Promise((resolve) => setTimeout(resolve, 250));
  }
  throw new Error(`no confirmation e-mail for ${email}`);
}

async function provision(index) {
  const email = `load-${crypto.randomUUID().slice(0, 8)}@example.com`;
  const password = `load ${crypto.randomUUID()}`;
  const registered = await json(`${urls.identity}/customers`, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ email, password }) });
  if (registered.status !== 202) throw new Error(`register ${index} answered ${registered.status}`);
  const confirmed = await json(`${urls.identity}/customers/confirm`, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ token: await confirmationToken(email) }) });
  if (confirmed.status !== 204) throw new Error(`confirm ${index} answered ${confirmed.status}`);
  const login = await json(`${urls.identity}/sessions`, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ email, password }) });
  if (login.status !== 200) throw new Error(`login ${index} answered ${login.status}`);
  const token = login.body.accessToken;
  const holder = login.body.customerId;
  const headers = { "Content-Type": "application/json", Authorization: `Bearer ${token}` };
  const opened = await json(`${urls.accounts}/accounts`, { method: "POST", headers: { ...headers, "Idempotency-Key": crypto.randomUUID() }, body: JSON.stringify({ holderId: holder, currency: "BRL" }) });
  if (opened.status !== 201) throw new Error(`open account ${index} answered ${opened.status}`);
  const account = opened.body.accountId;
  const funded = await json(`${urls.accounts}/accounts/${account}/deposits`, { method: "POST", headers: { ...headers, "Idempotency-Key": crypto.randomUUID() }, body: JSON.stringify({ amount: 1000000 }) });
  if (funded.status !== 200) throw new Error(`fund ${index} answered ${funded.status}`);
  return { token, account, headers };
}

const classify = (status) => (status >= 200 && status < 300 ? "ok" : status === 429 ? "throttled" : status === 503 ? "shed" : "error");

async function runStep(name, vus, users, action) {
  const durations = [];
  const counts = { ok: 0, throttled: 0, shed: 0, error: 0 };
  const failures = new Map();
  const extra = [];
  const deadline = performance.now() + stepSeconds * 1000;
  const started = performance.now();
  await Promise.all(
    Array.from({ length: vus }, async (_, v) => {
      const user = users[v % users.length];
      const peer = users[(v + 1) % users.length];
      while (performance.now() < deadline) {
        const t0 = performance.now();
        let kind;
        try {
          const result = await action(user, peer);
          kind = classify(result.status);
          if (kind === "error") failures.set(result.status, (failures.get(result.status) ?? 0) + 1);
          if (result.id) extra.push({ id: result.id, at: performance.now() });
        } catch (e) {
          kind = "error";
          failures.set(String(e.cause?.code ?? e.name), (failures.get(String(e.cause?.code ?? e.name)) ?? 0) + 1);
        }
        durations.push(performance.now() - t0);
        counts[kind]++;
      }
    }),
  );
  const seconds = (performance.now() - started) / 1000;
  const sorted = durations.slice().sort((a, b) => a - b);
  const total = durations.length;
  return {
    scenario: name,
    concurrency: vus,
    seconds: round(seconds),
    requests: total,
    throughputPerSecond: round(total / seconds),
    okPerSecond: round(counts.ok / seconds),
    p50ms: round(percentile(sorted, 50)),
    p95ms: round(percentile(sorted, 95)),
    p99ms: round(percentile(sorted, 99)),
    maxMs: round(sorted.at(-1) ?? null),
    ok: counts.ok,
    throttled429: counts.throttled,
    shed503: counts.shed,
    errors: counts.error,
    errorRate: round((counts.error / Math.max(1, total)) * 100),
    errorDetail: Object.fromEntries(failures),
    ids: extra,
  };
}

const actions = {
  reads: (u) => fetch(`${urls.accounts}/accounts/${u.account}`, { headers: u.headers }).then(async (r) => (await r.arrayBuffer(), { status: r.status })),
  deposits: (u) =>
    fetch(`${urls.accounts}/accounts/${u.account}/deposits`, { method: "POST", headers: { ...u.headers, "Idempotency-Key": crypto.randomUUID() }, body: JSON.stringify({ amount: 1 }) }).then(async (r) => (await r.arrayBuffer(), { status: r.status })),
  transfers: (u, peer) => {
    const id = crypto.randomUUID();
    return fetch(`${urls.transfers}/transfers`, { method: "POST", headers: { ...u.headers, "Idempotency-Key": id }, body: JSON.stringify({ fromAccountId: u.account, toAccountId: peer.account, amount: 1 }) }).then(async (r) => ({ status: r.status, id: r.status === 202 ? (await r.json()).transferId : (await r.arrayBuffer(), undefined) }));
  },
};

async function drain(accepted, user) {
  const sample = accepted.length <= 100 ? accepted.slice() : Array.from({ length: 99 }, (_, i) => accepted[Math.floor((i * accepted.length) / 99)]).concat(accepted.at(-1));
  const pending = new Map(sample.map((x) => [x.id, x.at]));
  const finishedAfter = [];
  let endedOtherwise = 0;
  const started = performance.now();
  while (pending.size > 0 && performance.now() - started < drainSeconds * 1000) {
    const ids = [...pending.keys()];
    for (let i = 0; i < ids.length; i += 8) {
      await Promise.all(
        ids.slice(i, i + 8).map(async (id) => {
          const r = await json(`${urls.transfers}/transfers/${id}`, { headers: user.headers });
          const status = r.body?.status;
          if (status === "Completed" || status === "Compensated" || status === "NeedsAttention") {
            finishedAfter.push((performance.now() - pending.get(id)) / 1000);
            if (status !== "Completed") endedOtherwise++;
            pending.delete(id);
          }
        }),
      );
    }
    if (pending.size > 0) await new Promise((r) => setTimeout(r, 500));
  }
  const sorted = finishedAfter.slice().sort((a, b) => a - b);
  const last = accepted.at(-1);
  const first = accepted[0];
  const lastDone = pending.has(last.id) ? null : (performance.now() - last.at) / 1000;
  return {
    accepted: accepted.length,
    sampled: sample.length,
    sampleFinished: sorted.length,
    sampleEndedOtherwise: endedOtherwise,
    sampleStillRunning: pending.size,
    sampleSecondsToFinishP50: round(percentile(sorted, 50)),
    sampleSecondsToFinishP95: round(percentile(sorted, 95)),
    sampleSecondsToFinishMax: round(sorted.at(-1) ?? null),
    backlogClearedSecondsAfterLastAccept: pending.has(last.id) ? null : round((performance.now() - started) / 1000),
    sagasPerSecondEndToEnd: lastDone === null ? null : round(accepted.length / ((last.at - first.at) / 1000 + lastDone)),
  };
}

const startedAt = new Date().toISOString();
process.stderr.write(`provisioning ${maxVus} customers\n`);
const users = [];
for (let i = 0; i < maxVus; i += 8) {
  users.push(...(await Promise.all(Array.from({ length: Math.min(8, maxVus - i) }, (_, k) => provision(i + k)))));
}

const results = [];
const drains = {};
for (const name of scenarios) {
  const ids = [];
  for (const vus of name === "transfers" ? transferSteps : steps) {
    if (pauseSeconds > 0 && results.length > 0) await new Promise((r) => setTimeout(r, pauseSeconds * 1000));
    process.stderr.write(`${name} at ${vus} concurrent\n`);
    const result = await runStep(name, vus, users, actions[name]);
    ids.push(...result.ids);
    delete result.ids;
    results.push(result);
    process.stderr.write(`  ${result.throughputPerSecond}/s p50 ${result.p50ms} p95 ${result.p95ms} p99 ${result.p99ms} ok ${result.ok} 429 ${result.throttled429} 503 ${result.shed503} err ${result.errors}\n`);
  }
  if (name === "transfers") drains.transfers = await drain(ids, users[0]);
}

const report = {
  label,
  note: "local, single node, Docker, not a capacity claim",
  startedAt,
  node: process.version,
  stepSeconds,
  pauseSeconds,
  steps,
  transferSteps,
  results,
  drains,
};
if (out) writeFileSync(out, `${JSON.stringify(report, null, 2)}\n`);
console.log(JSON.stringify(report, null, 2));

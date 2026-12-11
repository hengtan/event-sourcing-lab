import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import test from "node:test";
import { examplesOf, jsonContent, mergeSpec, operationsOf } from "../../scripts/openapi-merge.mjs";
import { confirmationToken, stackIsUp, urls } from "./stack.mjs";
import { validatorFor } from "./schema.mjs";

const up = await stackIsUp();
const skip = !up && process.env.DOCS_SKIP_LIVE === "1" ? "stack is not up and DOCS_SKIP_LIVE=1" : false;
if (!up && !skip) throw new Error("the live example tests need the stack (make up-services up-transfers up-ledger); set DOCS_SKIP_LIVE=1 to skip knowingly");

const specs = {};
const examples = {};
const find = (service, id) => {
  specs[service] ??= mergeSpec(service, "en").spec;
  return operationsOf(specs[service]).find((o) => o.operation.operationId === id);
};

async function send(service, id, { path = {}, headers = {}, body, token, overrides } = {}) {
  const found = find(service, id);
  examples[service] ??= examplesOf(service);
  const example = examples[service][id];
  const requestBody = overrides ?? (body !== undefined ? body : example.request);
  const route = found.path.replace(/\{(\w+)\}/g, (_, name) => path[name]);
  const response = await fetch(`${urls[service]}${route}`, {
    method: found.method.toUpperCase(),
    headers: { ...(requestBody === undefined ? {} : { "Content-Type": "application/json" }), ...(token ? { Authorization: `Bearer ${token}` } : {}), ...headers },
    body: requestBody === undefined ? undefined : JSON.stringify(requestBody),
  });
  const text = await response.text();
  return { status: response.status, body: text ? JSON.parse(text) : null, example, found };
}

function sameShape(actual, documented, where) {
  if (documented === null || documented === undefined) return;
  if (Array.isArray(documented)) {
    assert.ok(Array.isArray(actual), `${where}: expected an array`);
    if (documented.length && actual.length) sameShape(actual[0], documented[0], `${where}[0]`);
    return;
  }
  if (typeof documented === "object") {
    assert.equal(typeof actual, "object", `${where}: expected an object`);
    for (const key of Object.keys(documented)) {
      assert.ok(key in actual, `${where}: the example documents "${key}" but the service no longer returns it`);
      sameShape(actual[key], documented[key], `${where}.${key}`);
    }
    for (const key of Object.keys(actual)) assert.ok(key in documented || actual[key] === null, `${where}: the service returns "${key}" which the example does not show`);
    return;
  }
  assert.equal(typeof actual, typeof documented, `${where}: type differs from the example`);
}

function judge(label, result, service) {
  const codes = Object.keys(result.example.responses);
  assert.ok(codes.includes(String(result.status)), `${label}: answered ${result.status}, the example documents ${codes.join(", ")}`);
  const documented = result.example.responses[String(result.status)];
  const validate = validatorFor(specs[service]);
  const schema = jsonContent(result.found.operation.responses[String(result.status)])?.schema;
  if (documented !== null) {
    assert.deepEqual(validate(schema, result.body), [], `${label}: the real answer does not match the contract schema`);
    sameShape(result.body, documented, label);
  } else assert.equal(result.body, null, `${label}: the example says no body`);
}

const flow = {};

test("register, confirm, login and refresh behave as their examples say", { skip }, async () => {
  const email = `docs-${randomUUID().slice(0, 8)}@example.com`;
  const password = `docs ${randomUUID()}`;
  find("identity", "register");
  const registered = await send("identity", "register", { overrides: { email, password } });
  judge("register", registered, "identity");
  const confirmed = await send("identity", "confirmEmail", { overrides: { token: await confirmationToken(email) } });
  judge("confirmEmail", confirmed, "identity");
  const login = await send("identity", "login", { overrides: { email, password } });
  judge("login", login, "identity");
  const refreshed = await send("identity", "refreshSession", { overrides: { refreshToken: login.body.refreshToken } });
  judge("refreshSession", refreshed, "identity");
  const relogin = await send("identity", "login", { overrides: { email, password } });
  Object.assign(flow, { token: relogin.body.accessToken, customerId: relogin.body.customerId });
});

test("open account, deposit, transfer out and start transfer behave as their examples say", { skip }, async () => {
  const { token, customerId } = flow;
  assert.ok(token, "the identity flow must have run first");
  const open = async () => {
    const result = await send("accounts", "openAccount", { token, headers: { "Idempotency-Key": randomUUID() }, overrides: { holderId: customerId, currency: "BRL" } });
    return result;
  };
  const first = await open();
  judge("openAccount", first, "accounts");
  const second = await open();
  const deposit = await send("accounts", "deposit", { token, path: { id: first.body.accountId }, headers: { "Idempotency-Key": randomUUID() } });
  judge("deposit", deposit, "accounts");
  const out = await send("accounts", "transferOut", { token, path: { id: first.body.accountId }, overrides: { destinationAccountId: second.body.accountId, amount: 10, reference: `docs-${randomUUID()}` } });
  judge("transferOut", out, "accounts");
  const transfer = await send("transfers", "startTransfer", { token, headers: { "Idempotency-Key": randomUUID() }, overrides: { fromAccountId: first.body.accountId, toAccountId: second.body.accountId, amount: 250 } });
  judge("startTransfer", transfer, "transfers");
});

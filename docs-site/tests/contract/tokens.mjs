import { createHmac, randomUUID } from "node:crypto";
import { confirmationToken, urls } from "../examples/stack.mjs";

const key = process.env.AUTH_SIGNING_KEY;
if (!key) throw new Error("AUTH_SIGNING_KEY is needed to sign the operator and service test tokens (it is in .env)");

function signed(subject, role, tenant = "default") {
  const b64 = (o) => Buffer.from(JSON.stringify(o)).toString("base64url");
  const now = Math.floor(Date.now() / 1000);
  const head = b64({ alg: "HS256", typ: "JWT" });
  const body = b64({ sub: subject, role, tenant, jti: randomUUID(), iss: "lab-identity", aud: "lab", iat: now, nbf: now, exp: now + 1800 });
  return `${head}.${body}.${createHmac("sha256", key).update(`${head}.${body}`).digest("base64url")}`;
}

const email = `contract-${randomUUID().slice(0, 8)}@example.com`;
const password = `contract ${randomUUID()}`;
const post = (path, body) => fetch(`${urls.identity}${path}`, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) });
await post("/customers", { email, password });
await post("/customers/confirm", { token: await confirmationToken(email) });
const login = await (await post("/sessions", { email, password })).json();

console.log(JSON.stringify({
  customer: login.accessToken,
  customerId: login.customerId,
  operator: signed(randomUUID(), "operator"),
  service: signed(randomUUID(), "service"),
}));

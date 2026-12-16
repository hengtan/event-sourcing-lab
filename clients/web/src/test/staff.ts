import { createHmac, randomUUID } from "node:crypto";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";

function signingKey(): string {
  if (process.env.AUTH_SIGNING_KEY) return process.env.AUTH_SIGNING_KEY;
  const line = readFileSync(resolve(process.cwd(), "../../.env"), "utf8").split("\n").find((l) => l.startsWith("AUTH_SIGNING_KEY="));
  if (!line) throw new Error("AUTH_SIGNING_KEY is needed to act as staff (it is in .env)");
  return line.slice("AUTH_SIGNING_KEY=".length).trim();
}

export function staffHeaders(tenant = "default"): Record<string, string> {
  const b64 = (o: object) => Buffer.from(JSON.stringify(o)).toString("base64url");
  const now = Math.floor(Date.now() / 1000);
  const head = b64({ alg: "HS256", typ: "JWT" });
  const body = b64({ sub: "stock-keeper", role: "operator", tenant, jti: randomUUID(), iss: "lab-identity", aud: "lab", iat: now, nbf: now, exp: now + 300 });
  return { Authorization: `Bearer ${head}.${body}.${createHmac("sha256", signingKey()).update(`${head}.${body}`).digest("base64url")}` };
}

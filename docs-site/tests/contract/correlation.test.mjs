import assert from "node:assert/strict";
import { connect } from "node:net";
import test from "node:test";
import { stackIsUp, urls } from "../examples/stack.mjs";

const up = await stackIsUp();
if (!up && process.env.DOCS_SKIP_LIVE !== "1") throw new Error("these tests need the stack");

function raw(service, headerValue) {
  const { hostname, port } = new URL(urls[service]);
  return new Promise((resolve, reject) => {
    const socket = connect(Number(port), hostname, () => {
      socket.write(`GET /health HTTP/1.1\r\nHost: ${hostname}\r\nX-Correlation-Id: ${headerValue}\r\nConnection: close\r\n\r\n`);
    });
    let data = "";
    socket.on("data", (d) => (data += d));
    socket.on("end", () => resolve(Number(/^HTTP\/1\.1 (\d{3})/.exec(data)?.[1])));
    socket.on("error", reject);
  });
}

const todo = "reported in docs-site/CONTRACT-FINDINGS.md: a correlation id with control characters is echoed into the response header and ends in a 500";

for (const service of ["accounts", "transfers", "orders"]) {
  test(`${service} never answers 5xx to a malformed X-Correlation-Id`, { todo, skip: !up }, async () => {
    assert.ok((await raw(service, "a\x01b")) < 500);
  });
}

import { createLabClient, newIdempotencyKey } from "@lab/api-client";
import { confirmationToken } from "./mailbox";
import { staffHeaders } from "./staff";
import { describe, expect, it } from "vitest";
import { labelFor } from "../features/account/model";
import { isSettled } from "../features/order/model";
import { readOrder } from "../features/order/useOrder";
import { failureText, isFinal, stepsFrom, type TransferView } from "../features/transfer/model";

const live = process.env.LAB_LIVE === "1";
const session: { token?: string; id?: string } = {};
const lab = createLabClient({}, { token: () => session.token });

if (live) {
  const email = `live-${crypto.randomUUID().slice(0, 8)}@example.com`;
  const password = `live ${crypto.randomUUID()}`;
  await lab.identity.POST("/customers", { body: { email, password } });
  await lab.identity.POST("/customers/confirm", { body: { token: await confirmationToken(email) } });
  const login = await lab.identity.POST("/sessions", { body: { email, password } });
  session.token = login.data!.accessToken;
  session.id = login.data!.customerId;
}

describe.skipIf(!live)("the real Accounts service, as the screen reads it", () => {
  const header = () => ({ "Idempotency-Key": newIdempotencyKey() });

  it("reports every statement kind the screen can label, with outgoing amounts signed", async () => {
    const opened = await lab.accounts.POST("/accounts", { params: { header: header() }, body: { holderId: session.id!, currency: "BRL" } });
    const path = { id: opened.data!.accountId };
    await lab.accounts.POST("/accounts/{id}/deposits", { params: { path, header: header() }, body: { amount: 100 } });
    await lab.accounts.POST("/accounts/{id}/withdrawals", { params: { path, header: header() }, body: { amount: 30 } });
    await lab.accounts.POST("/accounts/{id}/card-purchases", { params: { path, header: header() }, body: { amount: 5, merchant: "Loja" } });

    const ledger = await lab.accounts.GET("/accounts/{id}/ledger", { params: { path, header: {} } });
    let lines: { kind: string; amount: number; at: string; merchant?: string | null }[] = [];
    for (let i = 0; i < 20 && lines.length - 1 < ledger.data!.version; i++) {
      await new Promise((r) => setTimeout(r, 300));
      lines = (await lab.accounts.GET("/accounts/{id}/statement", { params: { path, header: {} } })).data!.lines;
    }

    expect(lines.length - 1).toBe(ledger.data!.version);
    for (const line of lines) expect(labelFor(line.kind)).not.toBe(line.kind);
    expect(lines.find((l) => l.kind === "withdrawal")!.amount).toBe(-30);
    expect(lines.find((l) => l.kind === "card-purchase")!.amount).toBe(-5);
    expect(lines.find((l) => l.kind === "card-purchase")!.merchant).toBe("Loja");
    expect(lines.filter((l) => l.kind !== "card-purchase").every((l) => !l.merchant)).toBe(true);
    expect(lines.reduce((sum, l) => sum + l.amount, 0)).toBe(ledger.data!.balance);
  });

  it("answers balance-at with the number of events applied up to that line", async () => {
    const opened = await lab.accounts.POST("/accounts", { params: { header: header() }, body: { holderId: session.id!, currency: "BRL" } });
    const path = { id: opened.data!.accountId };
    await lab.accounts.POST("/accounts/{id}/deposits", { params: { path, header: header() }, body: { amount: 50 } });
    let lines: { at: string }[] = [];
    for (let i = 0; i < 20 && lines.length < 2; i++) {
      await new Promise((r) => setTimeout(r, 300));
      lines = (await lab.accounts.GET("/accounts/{id}/statement", { params: { path, header: {} } })).data!.lines;
    }
    const first = await lab.accounts.GET("/accounts/{id}/balance-at", { params: { path, query: { at: lines[0]!.at }, header: {} } });
    expect(first.data).toMatchObject({ balance: 0, eventsApplied: 1 });
  });
});


describe.skipIf(!live)("the real Transfers and Checkout services, as the screens read them", () => {
  const header = () => ({ "Idempotency-Key": newIdempotencyKey() });
  const settle = async <T,>(read: () => Promise<T>, done: (value: T) => boolean): Promise<T> => {
    let value = await read();
    for (let i = 0; i < 40 && !done(value); i++) {
      await new Promise((r) => setTimeout(r, 300));
      value = await read();
    }
    return value;
  };
  const openFunded = async (amount: number) => {
    const opened = await lab.accounts.POST("/accounts", { params: { header: header() }, body: { holderId: session.id!, currency: "BRL" } });
    const id = opened.data!.accountId;
    await lab.accounts.POST("/accounts/{id}/deposits", { params: { path: { id }, header: header() }, body: { amount } });
    return id;
  };
  const runTransfer = async (fromAccountId: string, toAccountId: string, amount: number): Promise<TransferView> => {
    const started = await lab.transfers.POST("/transfers", { params: { header: header() }, body: { fromAccountId, toAccountId, amount } });
    const id = started.data!.transferId;
    return settle(async () => (await lab.transfers.GET("/transfers/{id}", { params: { path: { id }, header: {} } })).data!, isFinal);
  };

  it("completes a transfer and the timeline labels every step as done", async () => {
    const from = await openFunded(100);
    const to = await openFunded(0);
    const result = await runTransfer(from, to, 40);
    expect(result.status).toBe("Completed");
    expect(stepsFrom(result.history).map((s) => s.state)).toEqual(["done", "done", "done"]);
  });

  it("compensates a transfer to a missing account and the screen can explain it", async () => {
    const from = await openFunded(100);
    const result = await runTransfer(from, crypto.randomUUID(), 25);
    expect(result.status).toBe("Compensated");
    const steps = stepsFrom(result.history);
    expect(steps.map((s) => s.state)).toEqual(["compensated", "failed", "waiting"]);
    expect(steps[0]!.wasDone).toBe(true);
    expect(failureText(result.failureReason)).toBe("Uma das contas não existe.");
    const ledger = await lab.accounts.GET("/accounts/{id}/ledger", { params: { path: { id: from }, header: {} } });
    expect(ledger.data!.balance).toBe(100);
  });

  it("cancels an order without stock and reads every reaction without errors", async () => {
    const sku = `SKU-LIVE-${Date.now()}`;
    const placed = await lab.orders.POST("/orders", {
      params: { header: header() },
      body: { customerId: session.id!, customerEmail: "live@example.com", lines: [{ sku, quantity: 1, unitPrice: 10 }] },
    });
    const snapshot = await settle(() => readOrder(lab, placed.data!.orderId), isSettled);
    expect(snapshot.order.status).toBe("Cancelled");
    expect(snapshot.order.reason).toBe(`out_of_stock:${sku}`);
    expect(snapshot.reactions.payment).toBeUndefined();
    expect(snapshot.reactions.notifications.length).toBeGreaterThan(0);
  });

  it("completes an order with stock and shows payment, invoice and notification", async () => {
    const sku = `SKU-LIVE-${Date.now()}`;
    await lab.inventory.PUT("/stock/{sku}", { params: { path: { sku }, header: {} }, body: { available: 5 }, headers: staffHeaders() });
    const placed = await lab.orders.POST("/orders", {
      params: { header: header() },
      body: { customerId: session.id!, customerEmail: "live@example.com", lines: [{ sku, quantity: 1, unitPrice: 49.9 }] },
    });
    const snapshot = await settle(() => readOrder(lab, placed.data!.orderId), isSettled);
    expect(snapshot.order.status).toBe("Completed");
    expect(snapshot.reactions.payment?.status).toBe("Approved");
    expect(snapshot.reactions.invoice?.number).toMatch(/^NF-/);
    expect(snapshot.reactions.notifications.length).toBeGreaterThan(0);
  });
});


describe.skipIf(!live)("privacy, stock and the workshop on the real services", () => {
  const header = () => ({ "Idempotency-Key": newIdempotencyKey() });
  const adminKey = process.env.LAB_ADMIN_KEY;
  const settle = async <T,>(read: () => Promise<T>, done: (value: T) => boolean): Promise<T> => {
    let value = await read();
    for (let i = 0; i < 40 && !done(value); i++) {
      await new Promise((r) => setTimeout(r, 300));
      value = await read();
    }
    return value;
  };

  it("erases the personal data and the order stays, with the recipient unreadable", async () => {
    const sku = `SKU-PRIV-${Date.now()}`;
    const customerId = session.id!;
    await lab.inventory.PUT("/stock/{sku}", { params: { path: { sku }, header: {} }, body: { available: 3 }, headers: staffHeaders() });
    const placed = await lab.orders.POST("/orders", {
      params: { header: header() },
      body: { customerId, customerEmail: "privacidade@example.com", lines: [{ sku, quantity: 1, unitPrice: 20 }] },
    });
    const orderId = placed.data!.orderId;
    const before = await settle(() => readOrder(lab, orderId), isSettled);
    expect(before.reactions.notifications[0]?.recipient).toBe("privacidade@example.com");

    const erased = await lab.orders.DELETE("/customers/{customerId}/personal-data", { params: { path: { customerId }, header: {} } });
    expect(erased.response.ok).toBe(true);

    const after = await readOrder(lab, orderId);
    expect(after.order.status).toBe("Completed");
    expect(after.order.total).toBe(before.order.total);
    expect(after.reactions.invoice?.number).toBe(before.reactions.invoice?.number);
    expect(after.reactions.notifications[0]?.recipient).toBe("[erased]");
  });

  it("reads and sets the stock of a sku", async () => {
    const sku = `SKU-STOCK-${Date.now()}`;
    const refused = await lab.inventory.PUT("/stock/{sku}", { params: { path: { sku }, header: {} }, body: { available: 7 } });
    expect(refused.response.status).toBe(403);
    const set = await lab.inventory.PUT("/stock/{sku}", { params: { path: { sku }, header: {} }, body: { available: 7 }, headers: staffHeaders() });
    expect(set.data).toEqual({ sku, available: 7 });
    const read = await lab.inventory.GET("/stock/{sku}", { params: { path: { sku }, header: {} } });
    expect(read.data?.available).toBe(7);
  });

  it.skipIf(!adminKey)("rejects a wrong operator key and rebuilds the read model so the statement comes back identical", async () => {
    const denied = await lab.accounts.POST("/admin/projections/{name}/rebuild", { params: { path: { name: "accounts-read-model" }, header: { "X-Admin-Key": "chave-errada" } } });
    expect(denied.response.status).toBe(401);

    const opened = await lab.accounts.POST("/accounts", { params: { header: header() }, body: { holderId: session.id!, currency: "BRL" } });
    const path = { id: opened.data!.accountId };
    await lab.accounts.POST("/accounts/{id}/deposits", { params: { path, header: header() }, body: { amount: 80 } });
    const lines = async () => (await lab.accounts.GET("/accounts/{id}/statement", { params: { path, header: {} } })).data?.lines ?? [];
    const before = await settle(lines, (l) => l.length === 2);
    expect(before).toHaveLength(2);

    const accepted = await lab.accounts.POST("/admin/projections/{name}/rebuild", { params: { path: { name: "accounts-read-model" }, header: { "X-Admin-Key": adminKey! } } });
    expect(accepted.response.status).toBe(202);
    const after = await settle(lines, (l) => l.length === 2);
    expect(after.map((l) => [l.kind, l.amount])).toEqual(before.map((l) => [l.kind, l.amount]));
  });
});

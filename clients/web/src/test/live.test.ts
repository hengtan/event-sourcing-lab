import { createLabClient, newIdempotencyKey } from "@lab/api-client";
import { describe, expect, it } from "vitest";
import { kindLabel } from "../features/account/model";

const live = process.env.LAB_LIVE === "1";

describe.skipIf(!live)("the real Accounts service, as the screen reads it", () => {
  const lab = createLabClient();
  const header = () => ({ "Idempotency-Key": newIdempotencyKey() });

  it("reports every statement kind the screen can label, with outgoing amounts signed", async () => {
    const opened = await lab.accounts.POST("/accounts", { params: { header: header() }, body: { holderId: crypto.randomUUID(), currency: "BRL" } });
    const path = { id: opened.data!.accountId };
    await lab.accounts.POST("/accounts/{id}/deposits", { params: { path, header: header() }, body: { amount: 100 } });
    await lab.accounts.POST("/accounts/{id}/withdrawals", { params: { path, header: header() }, body: { amount: 30 } });
    await lab.accounts.POST("/accounts/{id}/card-purchases", { params: { path, header: header() }, body: { amount: 5, merchant: "Loja" } });

    const ledger = await lab.accounts.GET("/accounts/{id}/ledger", { params: { path, header: {} } });
    let lines: { kind: string; amount: number; at: string }[] = [];
    for (let i = 0; i < 20 && lines.length - 1 < ledger.data!.version; i++) {
      await new Promise((r) => setTimeout(r, 300));
      lines = (await lab.accounts.GET("/accounts/{id}/statement", { params: { path, header: {} } })).data!.lines;
    }

    expect(lines.length - 1).toBe(ledger.data!.version);
    for (const line of lines) expect(Object.keys(kindLabel)).toContain(line.kind);
    expect(lines.find((l) => l.kind === "withdrawal")!.amount).toBe(-30);
    expect(lines.find((l) => l.kind === "card-purchase")!.amount).toBe(-5);
    expect(lines.reduce((sum, l) => sum + l.amount, 0)).toBe(ledger.data!.balance);
  });

  it("answers balance-at with the number of events applied up to that line", async () => {
    const opened = await lab.accounts.POST("/accounts", { params: { header: header() }, body: { holderId: crypto.randomUUID(), currency: "BRL" } });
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

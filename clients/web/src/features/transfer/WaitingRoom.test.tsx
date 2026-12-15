import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { setLocale } from "../../lib/i18n";
import type { TransfersApi } from "../../lib/lab";
import { TransferForm } from "./TransferForm";

const a = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4b3a";
const b = "1c1d4a3f-1b5a-4e4d-8e4f-9c8e7b6d5c4b";

type Header = Record<string, string>;

const queued = (position: number, queued: number) => ({
  data: undefined,
  error: { title: "transfer_queued", status: 503, retryAfterSeconds: 2, queueToken: "opaque.token", position, queued, estimatedWaitSeconds: 4 },
  response: new Response(null, { status: 503 }),
});
const ticket = (state: string, position: number) => ({
  data: { state, position, queued: 5, estimatedWaitSeconds: position * 2, pollAfterSeconds: 2, expiresAt: "2026-12-14T15:00:00Z", submitBefore: null },
  error: undefined,
  response: new Response(null, { status: 200 }),
});

function fakeRoom(reads: ReturnType<typeof ticket>[]) {
  const posts: Header[] = [];
  const gets: Header[] = [];
  const POST = vi.fn(async (_path: string, init: { params: { header: Header } }) => {
    posts.push(init.params.header);
    return posts.length === 1
      ? queued(3, 5)
      : { data: { transferId: "t-1", status: "Running", failureReason: null, history: [] }, error: undefined, response: new Response(null, { status: 202 }) };
  });
  let index = 0;
  const GET = vi.fn(async (_path: string, init: { params: { header: Header } }) => {
    gets.push(init.params.header);
    return reads[Math.min(index++, reads.length - 1)]!;
  });
  return { api: { transfers: { GET, POST } } as unknown as TransfersApi, posts, gets, GET };
}

function steps() {
  const waiting: (() => void)[] = [];
  return { wait: () => new Promise<void>((resolve) => void waiting.push(resolve)), next: () => waiting.shift()?.(), pending: () => waiting.length };
}

async function review(from: string, to: string, value: string, labels = { from: "Conta de origem", to: "Conta de destino", amount: "Valor", review: "Revisar transferência", confirm: "Confirmar transferência" }) {
  const user = userEvent.setup();
  await user.type(screen.getByLabelText(labels.from), from);
  await user.type(screen.getByLabelText(labels.to), to);
  await user.type(screen.getByLabelText(labels.amount), value);
  await user.click(screen.getByRole("button", { name: labels.review }));
  await user.click(await screen.findByRole("button", { name: labels.confirm }));
}

afterEach(() => setLocale("pt-BR"));

describe("TransferForm in the waiting room", () => {
  it("shows the position in a live region, polls, and sends the same key with the queue token once released", async () => {
    const { api, posts, gets } = fakeRoom([ticket("waiting", 1), ticket("released", 0)]);
    const timer = steps();
    let started = "";
    render(<TransferForm api={api} known={[]} onStarted={(id) => (started = id)} wait={timer.wait} />);

    await review(a, b, "25,00");

    const live = await screen.findByTestId("queue-position");
    expect(live).toHaveAttribute("aria-live", "polite");
    expect(live).toHaveTextContent("Posição 3 de 5. Espera estimada de 4 s.");
    expect(screen.getByRole("button", { name: "Confirmar transferência" })).toBeDisabled();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();

    await waitFor(() => expect(timer.pending()).toBe(1));
    timer.next();
    await waitFor(() => expect(live).toHaveTextContent("Posição 1 de 5."));
    await waitFor(() => expect(timer.pending()).toBe(1));
    timer.next();

    await waitFor(() => expect(started).toBe("t-1"));
    expect(gets.every((h) => h["Queue-Token"] === "opaque.token")).toBe(true);
    expect(posts).toHaveLength(2);
    expect(posts[0]!["Queue-Token"]).toBeUndefined();
    expect(posts[1]!["Queue-Token"]).toBe("opaque.token");
    expect(posts[1]!["Idempotency-Key"]).toBe(posts[0]!["Idempotency-Key"]);
  });

  it("stops polling when the customer leaves the line and says nothing was sent", async () => {
    const { api, GET, posts } = fakeRoom([ticket("waiting", 2)]);
    const timer = steps();
    render(<TransferForm api={api} known={[]} onStarted={() => {}} wait={timer.wait} />);
    await review(a, b, "25,00");
    await screen.findByTestId("transfer-queue");

    await userEvent.setup().click(screen.getByRole("button", { name: "Sair da fila" }));

    expect(await screen.findByText("Você saiu da fila. Nada foi enviado.")).toBeInTheDocument();
    expect(screen.queryByTestId("transfer-queue")).not.toBeInTheDocument();
    timer.next();
    await new Promise((r) => setTimeout(r, 20));
    expect(GET).not.toHaveBeenCalled();
    expect(posts).toHaveLength(1);
  });

  it("drops an expired place and explains how to get back in line", async () => {
    const expired = { data: undefined, error: { title: "queue_token_expired", status: 410 }, response: new Response(null, { status: 410 }) };
    const { api } = fakeRoom([expired as unknown as ReturnType<typeof ticket>]);
    const timer = steps();
    render(<TransferForm api={api} known={[]} onStarted={() => {}} wait={timer.wait} />);
    await review(a, b, "25,00");
    await screen.findByTestId("transfer-queue");
    await waitFor(() => expect(timer.pending()).toBe(1));

    timer.next();

    expect(await screen.findByRole("alert")).toHaveTextContent("O seu lugar na fila expirou e nada foi enviado.");
    expect(screen.queryByTestId("transfer-queue")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Confirmar transferência" })).toBeEnabled();
  });

  it("speaks English too", async () => {
    setLocale("en");
    const { api } = fakeRoom([ticket("waiting", 1)]);
    render(<TransferForm api={api} known={[]} onStarted={() => {}} wait={steps().wait} />);
    await review(a, b, "25.00", { from: "Source account", to: "Destination account", amount: "Amount", review: "Review transfer", confirm: "Confirm transfer" });

    expect(await screen.findByTestId("queue-position")).toHaveTextContent("Position 3 of 5. Estimated wait: 4 s.");
    expect(screen.getByRole("button", { name: "Leave the line" })).toBeInTheDocument();
  });
});

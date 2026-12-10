import { act, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { endSession, startSession } from "../../lib/session";
import { completedHistory, fakeTransfers, transfer } from "../../test/fakeFlows";
import { fakeStreams, state } from "../../test/fakeStreams";
import { TransferRun } from "./TransferRun";

const signIn = () => startSession({ token: "t", customerId: "c-1", email: "ana@example.com", expiresAt: Date.now() + 600_000 });

afterEach(() => {
  endSession();
  sessionStorage.clear();
});

function gate() {
  const waiting: (() => void)[] = [];
  return { wait: () => new Promise<void>((resolve) => void waiting.push(resolve)), release: () => waiting.splice(0).forEach((r) => r()), pending: () => waiting.length };
}

describe("TransferRun with a live stream", () => {
  it("stops polling once the stream is live and updates the receipt from each pushed transition", async () => {
    signIn();
    const { api, GET } = fakeTransfers([transfer("Running", ["debit-source:done"]), transfer("Running", ["debit-source:done"]), transfer("Completed", completedHistory)]);
    const live = fakeStreams();
    const timer = gate();
    render(<TransferRun api={api} id="t-1" wait={timer.wait} streams={live.streams} />);
    await screen.findByText("Acompanhando a transferência…");
    act(() => live.transfer.open());
    await act(async () => timer.release());
    await waitFor(() => expect(GET).toHaveBeenCalledTimes(2));
    await new Promise((r) => setTimeout(r, 30));
    expect(GET).toHaveBeenCalledTimes(2);
    expect(timer.pending()).toBe(0);
    expect(screen.queryByRole("button", { name: "Atualizar agora" })).not.toBeInTheDocument();

    act(() => live.transfer.emit(state("Completed", 5, "completed")));

    expect(await screen.findByRole("heading", { name: "Transferência concluída" })).toBeInTheDocument();
    expect(GET).toHaveBeenCalledTimes(3);
  });

  it("reads once per transition and skips one it has already seen", async () => {
    signIn();
    const { api, GET } = fakeTransfers([transfer("Running", ["debit-source:done"])]);
    const live = fakeStreams();
    const timer = gate();
    render(<TransferRun api={api} id="t-1" wait={timer.wait} streams={live.streams} />);
    await screen.findByText("Acompanhando a transferência…");
    act(() => live.transfer.open());
    await act(async () => timer.release());
    await waitFor(() => expect(GET).toHaveBeenCalledTimes(2));

    act(() => live.transfer.emit(state("Running", 2, "debit-source:done")));
    await waitFor(() => expect(GET).toHaveBeenCalledTimes(3));
    act(() => live.transfer.emit(state("Running", 2, "debit-source:done")));
    act(() => live.transfer.emit(state("Running", 1, "debit-source:done")));
    await new Promise((r) => setTimeout(r, 30));

    expect(GET).toHaveBeenCalledTimes(3);
  });

  it("goes back to polling when the stream was live and then gives up", async () => {
    signIn();
    const { api, GET } = fakeTransfers([transfer("Running", ["debit-source:done"]), transfer("Running", ["debit-source:done"]), transfer("Completed", completedHistory)]);
    const live = fakeStreams();
    let first = true;
    const wait = () => (first ? ((first = false), new Promise<void>(() => undefined)) : Promise.resolve());
    render(<TransferRun api={api} id="t-1" wait={wait} streams={live.streams} />);
    await screen.findByText("Acompanhando a transferência…");
    act(() => live.transfer.open());
    await act(async () => live.transfer.end({ reason: "failed" }));

    expect(await screen.findByRole("heading", { name: "Transferência concluída" })).toBeInTheDocument();
    expect(GET.mock.calls.length).toBeGreaterThanOrEqual(3);
  });

  it("keeps plain polling when streaming is refused", async () => {
    signIn();
    const { api } = fakeTransfers([transfer("Running", ["debit-source:done"]), transfer("Completed", completedHistory)]);
    const live = fakeStreams({ refuse: true });
    render(<TransferRun api={api} id="t-1" wait={() => Promise.resolve()} streams={live.streams} />);
    expect(await screen.findByRole("heading", { name: "Transferência concluída" })).toBeInTheDocument();
  });

  it("closes the stream on unmount", async () => {
    signIn();
    const { api } = fakeTransfers([transfer("Running", ["debit-source:done"])]);
    const live = fakeStreams();
    const view = render(<TransferRun api={api} id="t-1" wait={() => new Promise(() => undefined)} streams={live.streams} />);
    await screen.findByText("Acompanhando a transferência…");
    act(() => live.transfer.open());
    view.unmount();
    expect(live.transfer.close).toHaveBeenCalled();
  });
});

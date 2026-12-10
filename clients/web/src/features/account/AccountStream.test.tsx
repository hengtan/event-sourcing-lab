import { act, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { endSession, startSession } from "../../lib/session";
import { change, fakeStreams } from "../../test/fakeStreams";
import { fakeAccounts } from "../../test/fakeAccounts";
import { AccountScreen } from "./AccountScreen";

const id = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4b3a";
const instant = () => Promise.resolve();
const money = (text: string) => text.replace(/\s/g, " ");

const signIn = () => startSession({ token: "t", customerId: "c-1", email: "ana@example.com", expiresAt: Date.now() + 600_000 });

afterEach(() => {
  vi.useRealTimers();
  endSession();
  sessionStorage.clear();
});

async function elsewhere(fake: ReturnType<typeof fakeAccounts>, amount: number) {
  await fake.api.accounts.POST("/accounts/{id}/deposits" as never, { params: { header: { "Idempotency-Key": crypto.randomUUID() } }, body: { amount } } as never);
}

describe("AccountScreen with a live stream", () => {
  it("shows a deposit made elsewhere without a reload, and its line in the statement", async () => {
    signIn();
    const fake = fakeAccounts(id);
    const live = fakeStreams();
    render(<AccountScreen api={fake.api} id={id} wait={instant} streams={live.streams} />);
    expect(await screen.findByTestId("balance")).toHaveTextContent("R$ 0,00");
    act(() => live.account.open());

    await elsewhere(fake, 150);
    act(() => live.account.emit(change(150, 1)));

    await waitFor(() => expect(money(screen.getByTestId("balance").textContent!)).toBe("R$ 150,00"));
    expect(await screen.findByText("Depósito")).toBeInTheDocument();
  });

  it("ignores an event that is not newer than what is already shown, so it reads nothing more", async () => {
    signIn();
    const fake = fakeAccounts(id);
    const live = fakeStreams();
    render(<AccountScreen api={fake.api} id={id} wait={instant} streams={live.streams} />);
    await screen.findByTestId("balance");
    act(() => live.account.open());
    const reads = fake.GET.mock.calls.length;

    act(() => live.account.emit(change(0, 0)));
    await new Promise((r) => setTimeout(r, 50));

    expect(fake.GET.mock.calls.length).toBe(reads);
  });

  it("does not double read when the event is the echo of this screen's own write", async () => {
    signIn();
    const fake = fakeAccounts(id);
    const live = fakeStreams();
    render(<AccountScreen api={fake.api} id={id} wait={instant} streams={live.streams} />);
    await screen.findByTestId("balance");
    act(() => live.account.open());
    await elsewhere(fake, 40);
    act(() => live.account.emit(change(40, 1)));
    await waitFor(() => expect(money(screen.getByTestId("balance").textContent!)).toBe("R$ 40,00"));
    const reads = fake.GET.mock.calls.length;

    act(() => live.account.emit(change(40, 1)));
    await new Promise((r) => setTimeout(r, 50));

    expect(fake.GET.mock.calls.length).toBe(reads);
  });

  it("marks the balance as live only while the stream is open, with text for screen readers and no live region of its own", async () => {
    signIn();
    const fake = fakeAccounts(id);
    const live = fakeStreams();
    render(<AccountScreen api={fake.api} id={id} wait={instant} streams={live.streams} />);
    const badge = (await screen.findByText("Sincronizado")).closest(".badge")!;
    expect(badge).not.toHaveAttribute("data-live");
    expect(badge.textContent).not.toMatch(/ao vivo/);

    act(() => live.account.open());

    await waitFor(() => expect(badge).toHaveAttribute("data-live", "true"));
    expect(badge.textContent).toMatch(/ao vivo/);
    expect(badge.closest("[aria-live]")).toBeNull();
    expect(badge.querySelector("[aria-live]")).toBeNull();
  });

  it("falls back to reading the account on a timer when the stream gives up, and stops when it unmounts", async () => {
    signIn();
    const fake = fakeAccounts(id);
    const live = fakeStreams();
    const view = render(<AccountScreen api={fake.api} id={id} wait={instant} streams={live.streams} />);
    await screen.findByTestId("balance");
    act(() => live.account.open());
    vi.useFakeTimers();
    await act(async () => live.account.end({ reason: "failed" }));
    const reads = fake.GET.mock.calls.length;

    await act(async () => void (await vi.advanceTimersByTimeAsync(10_500)));

    expect(fake.GET.mock.calls.length).toBeGreaterThan(reads);
    view.unmount();
    const after = fake.GET.mock.calls.length;
    await vi.advanceTimersByTimeAsync(30_000);
    expect(fake.GET.mock.calls.length).toBe(after);
  });

  it("works exactly as before when no stream is offered", async () => {
    signIn();
    const fake = fakeAccounts(id);
    render(<AccountScreen api={fake.api} id={id} wait={instant} />);
    expect(await screen.findByTestId("balance")).toHaveTextContent("R$ 0,00");
    expect(screen.getByText("Sincronizado").closest(".badge")).not.toHaveAttribute("data-live");
  });

  it("closes the stream when the person leaves the screen", async () => {
    signIn();
    const fake = fakeAccounts(id);
    const live = fakeStreams();
    const view = render(<AccountScreen api={fake.api} id={id} wait={instant} streams={live.streams} />);
    await screen.findByTestId("balance");
    act(() => live.account.open());

    view.unmount();

    expect(live.account.close).toHaveBeenCalled();
  });
});

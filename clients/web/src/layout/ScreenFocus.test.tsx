import { act, render, screen, waitFor } from "@testing-library/react";
import { afterAll, afterEach, describe, expect, it, vi } from "vitest";
import { App } from "../App";
import { endSession, startSession } from "../lib/session";
import { fakeLab } from "../test/fakeFlows";
import { profile } from "../test/sessions";

const held = vi.hoisted(() => {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => (release = resolve));
  return { gate, release };
});

vi.mock("../features/stock/StockScreen", () => {
  throw new TypeError("Failed to fetch dynamically imported module");
});

vi.mock("../features/workshop/WorkshopScreen", async (importOriginal) => {
  await held.gate;
  return importOriginal();
});

const go = (hash: string) =>
  act(() => {
    window.location.hash = hash;
  });

describe("focus across screens loaded on demand", () => {
  afterEach(() => {
    endSession();
    window.history.replaceState(null, "", "/");
  });

  afterAll(() => held.release());

  it("moves focus to the heading of the page that says a screen's code failed, and to the next screen's heading after it", async () => {
    startSession(profile({ customerId: "00000000-0000-4000-8000-000000000001" }));
    const silence = vi.spyOn(console, "error").mockImplementation(() => undefined);
    render(<App api={fakeLab({ account: true })} />);
    await screen.findByRole("heading", { level: 1, name: "Suas contas" });

    go("#/stock");
    expect(await screen.findByText("Esta tela não carregou")).toBeInTheDocument();
    const failed = screen.getByRole("heading", { level: 1, name: "Estoque" });
    await waitFor(() => expect(failed).toHaveFocus());

    go("#/");
    const home = await screen.findByRole("heading", { level: 1, name: "Suas contas" });
    await waitFor(() => expect(home).toHaveFocus());
    silence.mockRestore();
  });

  it("moves focus to the heading of a screen visited again while another screen's code was still on its way", async () => {
    startSession(profile({ customerId: "00000000-0000-4000-8000-000000000001" }));
    render(<App api={fakeLab({ account: true })} />);
    await screen.findByRole("heading", { level: 1, name: "Suas contas" });

    go("#/workshop");
    expect(await screen.findByRole("status")).toHaveTextContent("Carregando");

    go("#/");
    const home = await screen.findByRole("heading", { level: 1, name: "Suas contas" });
    await waitFor(() => expect(home).toHaveFocus());
  });
});

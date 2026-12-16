import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it } from "vitest";
import { setLocale } from "../../lib/i18n";
import { endSession, startSession } from "../../lib/session";
import { compensatedHistory, completedHistory, fakeTransfers, transfer } from "../../test/fakeFlows";
import { profile } from "../../test/sessions";
import { TransferRun } from "./TransferRun";

const correlation = "c0ffee00-1111-4222-8333-444455556666";
const stamps = (history: readonly string[]) => history.map((entry, i) => ({ entry, at: `2026-12-09T11:00:0${i + 1}Z` }));
const run = (history: string[], status = "Compensated", extra = {}) =>
  render(<TransferRun api={fakeTransfers([transfer(status, history, null, "t-1", { steps: stamps(history), correlationId: correlation, ...extra })]).api} id="t-1" wait={() => Promise.resolve()} />);
const engineeringOn = () => localStorage.setItem("lab.engineering", "1");

afterEach(() => {
  endSession();
  sessionStorage.clear();
  localStorage.clear();
});

describe("TransferRun, the saga log", () => {
  it("opens the step by step with one line on what the steps are, for everyone", async () => {
    startSession(profile());
    run(completedHistory, "Completed");
    const section = await screen.findByRole("region", { name: "Passo a passo" });
    expect(section).toHaveTextContent("As etapas rodam uma de cada vez, e cada resultado fica registrado. Se uma falha, as que já foram feitas são desfeitas da última para a primeira.");
  });

  it("keeps the log out of the way until engineering details are on", async () => {
    startSession(profile());
    run(compensatedHistory);
    await screen.findByRole("heading", { name: "Transferência desfeita" });
    expect(screen.queryByTestId("saga-log-open")).not.toBeInTheDocument();
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("offers every entry behind one link, counted, and lists them raw and in plain words", async () => {
    startSession(profile());
    engineeringOn();
    run(compensatedHistory);
    const open = await screen.findByRole("button", { name: "Ver os 4 registros da saga" });
    await userEvent.setup().click(open);

    const dialog = await screen.findByRole("dialog", { name: "Registro da saga" });
    expect(dialog).toHaveAccessibleDescription(/O registro que a saga gravou, na ordem em que aconteceu\./);
    const rows = within(within(dialog).getByRole("list", { name: "Registros, do primeiro ao último" })).getAllByRole("listitem");
    expect(rows.map((r) => within(r).getByTestId("saga-log-entry").textContent)).toEqual(compensatedHistory);
    expect(rows[1]).toHaveTextContent("Creditar o destino: falhou");
    expect(rows[2]).toHaveTextContent("Debitar a origem: desfeito");
    expect(rows[3]).toHaveTextContent("Fim: o que tinha sido feito foi desfeito");
    expect(within(rows[0]!).getByText("11:00:01")).toHaveAttribute("datetime", "2026-12-09T11:00:01Z");
  });

  it("carries the correlation id and the trace of this transfer", async () => {
    startSession(profile());
    engineeringOn();
    run(completedHistory, "Completed");
    await userEvent.setup().click(await screen.findByTestId("saga-log-open"));
    const dialog = await screen.findByRole("dialog", { name: "Registro da saga" });
    expect(within(dialog).getByTestId("saga-log-correlation")).toHaveTextContent(correlation);
    expect(within(dialog).getByRole("button", { name: "Copiar ID de correlação" })).toBeInTheDocument();
    const trace = within(dialog).getByRole("link", { name: "Abrir este rastro no Jaeger" });
    expect(trace.getAttribute("href")).toContain(encodeURIComponent(correlation));
    expect(trace).toHaveAttribute("rel", "noopener noreferrer");
  });

  it("hands the focus back to the link that opened it when it closes", async () => {
    startSession(profile());
    engineeringOn();
    run(compensatedHistory);
    const user = userEvent.setup();
    const open = await screen.findByTestId("saga-log-open");
    await user.click(open);
    await screen.findByRole("dialog", { name: "Registro da saga" });
    await user.keyboard("{Escape}");
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
    await waitFor(() => expect(open).toHaveFocus());
  });

  it("shows no trace link when the transfer has no correlation id to search by", async () => {
    startSession(profile());
    engineeringOn();
    run(completedHistory, "Completed", { correlationId: null });
    await userEvent.setup().click(await screen.findByTestId("saga-log-open"));
    const dialog = await screen.findByRole("dialog", { name: "Registro da saga" });
    expect(within(dialog).getAllByRole("listitem")).toHaveLength(4);
    expect(within(dialog).queryByRole("link")).not.toBeInTheDocument();
  });

  it("counts one entry in the singular and offers nothing while the log is empty", async () => {
    startSession(profile());
    engineeringOn();
    const { unmount } = run(["debit-source:done"], "Running");
    expect(await screen.findByRole("button", { name: "Ver o registro da saga" })).toBeInTheDocument();
    unmount();
    run([], "Running");
    await screen.findByRole("heading", { name: "Em andamento" });
    expect(screen.queryByTestId("saga-log-open")).not.toBeInTheDocument();
  });

  it("shows the log to staff without the switch, and in English", async () => {
    setLocale("en");
    startSession(profile({ roles: ["operator"] }));
    run(compensatedHistory);
    await userEvent.setup().click(await screen.findByRole("button", { name: "View all 4 saga log entries" }));
    const dialog = await screen.findByRole("dialog", { name: "Saga log" });
    expect(dialog).toHaveTextContent("Debit the source: undone");
  });
});

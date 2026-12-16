import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { setLocale } from "../../lib/i18n";
import type { AccountsApi } from "../../lib/lab";
import { fakeAccounts } from "../../test/fakeAccounts";
import { AccountScreen } from "./AccountScreen";
import { JournalTally } from "./JournalStamp";
import { LineDrawer } from "./LineDrawer";
import type { JournalView, PostingView } from "./journal";
import type { Line } from "./model";

const account = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4b3a";
const plain = (text: string | null) => (text ?? "").replace(/\s/g, " ");
const line: Line = { id: `${account}:7`, kind: "card-purchase", eventType: "CardPurchaseAuthorized", amount: -64.9, at: "2026-12-09T00:00:00Z", reference: null, merchant: "Corner Coffee", correlationId: "corr-7", revision: 7 };
const customer = (debit: number, credit: number): PostingView => ({ ledger: "2010", ledgerName: "Depósitos de clientes", accountId: account, debit, credit });
const network = (debit: number, credit: number): PostingView => ({ ledger: "2020", ledgerName: "Rede do cartão a pagar", accountId: null, debit, credit });
const entry = (postings: PostingView[]): JournalView => ({ id: line.id, revision: 7, eventType: "CardPurchaseAuthorized", counterpartyAccountId: null, correlationId: "corr-7", kind: "card-purchase", at: line.at, reference: null, postings });
const drawer = (journal?: JournalView, currency = "BRL") => render(<LineDrawer open onOpenChange={vi.fn()} line={line} balance={2857.7} currency={currency} accountId={account} entry={journal} journalLoading={false} />);
const engineeringOn = () => localStorage.setItem("lab.engineering", "1");

afterEach(() => localStorage.clear());

describe("LineDrawer, the stamp on each journal entry", () => {
  it("opens the technical proof with one line on what is recorded and where the check runs", () => {
    engineeringOn();
    drawer(entry([customer(64.9, 0), network(0, 64.9)]));
    expect(screen.getByRole("region", { name: "Prova técnica" })).toHaveTextContent("O que o sistema gravou para este lançamento: o evento no fluxo da conta e as partidas que ele gerou no razão. A conferência é refeita aqui no navegador, sobre essas mesmas partidas.");
  });

  it("stamps an entry that closes and names no problem", () => {
    engineeringOn();
    drawer(entry([customer(64.9, 0), network(0, 64.9)]));
    const stamp = screen.getByTestId("journal-stamp");
    expect(stamp).toHaveTextContent("Fecha");
    expect(stamp).toHaveAttribute("data-problem", "none");
    expect(screen.queryByTestId("journal-problem")).not.toBeInTheDocument();
    expect(plain(screen.getByText("Débitos menos créditos").parentElement!.textContent)).toContain("R$ 0,00");
  });

  it("stamps an entry that does not close and says by how much debits and credits differ", () => {
    engineeringOn();
    drawer(entry([customer(64.9, 0), network(0, 64.89)]));
    const stamp = screen.getByTestId("journal-stamp");
    expect(stamp).toHaveTextContent("Não confere");
    expect(stamp).toHaveAttribute("data-problem", "difference");
    expect(plain(screen.getByTestId("journal-problem").textContent)).toBe("Débitos e créditos diferem em R$ 0,01.");
    expect(plain(screen.getByText("Débitos menos créditos").parentElement!.textContent)).toContain("R$ 0,01");
  });

  it("does not round a remainder below one cent down to nothing", () => {
    engineeringOn();
    drawer(entry([customer(64.904, 0), network(0, 64.9)]));
    expect(plain(screen.getByTestId("journal-problem").textContent)).toBe("Débitos e créditos diferem em R$ 0,004.");
    expect(plain(screen.getByText("Débitos menos créditos").parentElement!.textContent)).toContain("R$ 0,004");
  });

  it("names an entry whose postings on this account do not add up to the line", () => {
    engineeringOn();
    drawer(entry([customer(60, 0), network(0, 60)]));
    expect(screen.getByTestId("journal-stamp")).toHaveAttribute("data-problem", "line");
    expect(screen.getByTestId("journal-problem")).toHaveTextContent("As partidas desta conta não somam o valor do lançamento.");
  });

  it("names an entry with a single posting and one with an empty posting", () => {
    engineeringOn();
    const { unmount } = drawer(entry([customer(64.9, 0)]));
    expect(screen.getByTestId("journal-problem")).toHaveTextContent("Este lançamento tem menos de duas partidas.");
    unmount();
    drawer(entry([customer(64.9, 0), network(0, 64.9), network(0, 0)]));
    expect(screen.getByTestId("journal-problem")).toHaveTextContent("Uma partida não tem exatamente um lado com valor positivo.");
  });

  it("raises no alarm on a three-decimal currency that closes", () => {
    engineeringOn();
    render(<LineDrawer open onOpenChange={vi.fn()} line={{ ...line, amount: -0.01 }} currency="KWD" accountId={account} entry={entry([customer(0.005, 0), customer(0.005, 0), network(0, 0.01)])} journalLoading={false} />);
    expect(screen.getByTestId("journal-stamp")).toHaveAttribute("data-problem", "none");
  });

  it("stamps nothing when the line has no ledger postings, and nothing at all without engineering details", () => {
    engineeringOn();
    const { unmount } = drawer(undefined);
    expect(screen.getByText("Este lançamento não tem partidas no razão.")).toBeInTheDocument();
    expect(screen.queryByTestId("journal-stamp")).not.toBeInTheDocument();
    unmount();
    localStorage.clear();
    drawer(entry([customer(64.9, 0), network(0, 64.89)]));
    expect(screen.queryByTestId("journal-stamp")).not.toBeInTheDocument();
    expect(screen.queryByTestId("journal-problem")).not.toBeInTheDocument();
  });

  it("says it in English", () => {
    setLocale("en");
    engineeringOn();
    drawer(entry([customer(64.9, 0), network(0, 64.89)]));
    expect(screen.getByTestId("journal-stamp")).toHaveTextContent("Check failed");
    expect(screen.getByTestId("journal-problem")).toHaveTextContent("Debits and credits differ by R$0.01.");
  });
});

describe("JournalTally", () => {
  const tally = (balanced: number, total: number, first?: { revision: number; problem: "difference" | "line"; difference: number }) => {
    const view = render(<JournalTally summary={{ total, balanced, first }} currency="BRL" />);
    const text = plain(screen.getByTestId("journal-tally").textContent);
    view.unmount();
    return text;
  };

  it("counts the entries that close, agreeing in number", () => {
    expect(tally(7, 7)).toBe("7 de 7 lançamentos fecham");
    expect(tally(1, 1)).toBe("O único lançamento fecha");
    expect(tally(1, 3, { revision: 2, problem: "line", difference: 0 })).toContain("1 de 3 lançamentos fecha");
    expect(tally(0, 1, { revision: 1, problem: "line", difference: 0 })).toContain("O único lançamento não confere");
  });

  it("points at the first entry that fails and names its problem", () => {
    expect(tally(6, 7, { revision: 7, problem: "difference", difference: 0.01 })).toBe("6 de 7 lançamentos fechamO primeiro que não confere é a versão 7 do fluxo. Débitos e créditos diferem em R$ 0,01.");
  });
});

describe("AccountScreen, the ledger check in the details", () => {
  const instant = () => Promise.resolve();

  function withJournal(postings: (amount: number) => PostingView[]) {
    const base = fakeAccounts(account);
    const journal = vi.fn();
    const GET = async (path: string, init: { params: { query?: { at: string } } }) => {
      if (!path.endsWith("/journal")) return base.GET(path, init);
      journal();
      const statement = await base.GET("/accounts/{id}/statement", init);
      const lines = (statement.data as { lines: Line[] }).lines.filter((l) => l.amount !== 0);
      return { data: { accountId: account, entries: lines.map((l, i) => ({ id: l.id, revision: i + 1, eventType: l.eventType, kind: l.kind, at: l.at, reference: null, postings: postings(l.amount) })) }, response: new Response() };
    };
    return { api: { accounts: { GET, POST: base.POST } } as unknown as AccountsApi, journal };
  }

  async function depositAndOpenDetails(value: string) {
    const user = userEvent.setup();
    await screen.findByTestId("balance");
    await user.type(screen.getByLabelText("Valor"), value);
    await user.click(screen.getByRole("button", { name: "Confirmar" }));
    await screen.findByText("Depósito");
    await user.click(screen.getByRole("tab", { name: "Detalhes" }));
  }

  it("says how many journal entries close, checked again in the browser", async () => {
    engineeringOn();
    const { api } = withJournal((amount) => [{ ledger: "1010", ledgerName: "Caixa e liquidação", accountId: null, debit: amount, credit: 0 }, customer(0, amount)]);
    render(<AccountScreen api={api} id={account} wait={instant} />);
    await depositAndOpenDetails("150,00");
    const tally = await screen.findByTestId("journal-tally");
    expect(tally).toHaveTextContent("O único lançamento fecha");
    expect(within(screen.getByRole("tabpanel")).getByText("Conferência do razão")).toBeInTheDocument();
  });

  it("points at the entry that does not close", async () => {
    engineeringOn();
    const { api } = withJournal((amount) => [{ ledger: "1010", ledgerName: "Caixa e liquidação", accountId: null, debit: amount, credit: 0 }, customer(0, amount - 1)]);
    render(<AccountScreen api={api} id={account} wait={instant} />);
    await depositAndOpenDetails("150,00");
    const tally = await screen.findByTestId("journal-tally");
    expect(plain(tally.textContent)).toContain("O único lançamento não confere");
    expect(plain(tally.textContent)).toContain("a versão 1 do fluxo. Débitos e créditos diferem em R$ 1,00.");
  });

  it("neither reads the journal nor shows the check without engineering details", async () => {
    const { api, journal } = withJournal((amount) => [customer(0, amount)]);
    render(<AccountScreen api={api} id={account} wait={instant} />);
    await depositAndOpenDetails("150,00");
    await screen.findByText("Eventos registrados");
    await waitFor(() => expect(screen.queryByTestId("journal-tally")).not.toBeInTheDocument());
    expect(journal).not.toHaveBeenCalled();
  });
});

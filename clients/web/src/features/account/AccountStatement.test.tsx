import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { fakeAccounts } from "../../test/fakeAccounts";
import { AccountScreen } from "./AccountScreen";
import { AccountStatement } from "./AccountStatement";
import type { JournalView, PostingView } from "./journal";
import type { Line } from "./model";

const account = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4242";
const other = "7d1e5a90-3c2b-4f6a-8e1d-2a9b4c6d9911";
const correlation = "c0ffee00-1111-4222-8333-444455556666";
const plain = (text: string | null) => (text ?? "").replace(/\s/g, " ");

const lines: Line[] = [
  { id: `${account}:0`, kind: "account-opened", eventType: "AccountOpened", amount: 0, at: "2026-11-01T09:00:00Z", reference: null, revision: 0 },
  { id: `${account}:1`, kind: "deposit", eventType: "MoneyDeposited", amount: 2500, at: "2026-11-02T09:00:00Z", reference: "Salary", correlationId: correlation, revision: 1 },
  { id: `${account}:2`, kind: "transfer-out", eventType: "MoneyTransferred", amount: -300, at: "2026-11-20T09:00:00Z", reference: "seed:a:debit", counterpartyAccountId: other, correlationId: correlation, revision: 2 },
  { id: `${account}:3`, kind: "card-purchase", eventType: "CardPurchaseAuthorized", amount: -64.9, at: "2026-12-08T21:00:00Z", reference: null, merchant: "Corner Coffee", correlationId: correlation, revision: 3 },
];
const own = (debit: number, credit: number): PostingView => ({ ledger: "2010", ledgerName: "Depósitos de clientes", accountId: account, debit, credit });
const counter = (ledger: string, ledgerName: string, debit: number, credit: number): PostingView => ({ ledger, ledgerName, accountId: null, debit, credit });
const entryOf = (line: Line, postings: PostingView[]): JournalView => ({ id: line.id, revision: line.revision!, eventType: line.eventType, kind: line.kind, counterpartyAccountId: line.counterpartyAccountId ?? null, correlationId: line.correlationId ?? null, at: line.at, reference: line.reference, postings });
const entries: JournalView[] = [
  entryOf(lines[1]!, [counter("1010", "Caixa e liquidação", 2500, 0), own(0, 2500)]),
  entryOf(lines[2]!, [own(300, 0), counter("2040", "Compensação de transferências", 0, 300)]),
  entryOf(lines[3]!, [own(64.9, 0), counter("2020", "Rede do cartão a pagar", 0, 64.9)]),
];

const customer = (streamVersion = 3) => render(<AccountStatement version="customer" lines={lines} streamVersion={streamVersion} currency="BRL" accountId={account} journal={{ failed: false }} />);
const technical = (journal: { entries?: JournalView[]; failed: boolean; reload?: () => void; reloading?: boolean }, shown: Line[] = lines, streamVersion = 3) =>
  render(<AccountStatement version="technical" lines={shown} streamVersion={streamVersion} currency="BRL" accountId={account} journal={journal} />);

describe("AccountStatement, the customer version", () => {
  it("reads the movements oldest first with the balance after each one and the totals of the period", () => {
    customer();
    const section = screen.getByRole("region", { name: "Extrato do cliente" });
    const rows = within(within(section).getByRole("list", { name: "Movimentações do extrato" })).getAllByRole("listitem");
    expect(rows.map((r) => within(r).getByText(/Depósito|Para|Corner/).textContent)).toEqual(["Depósito", "Para •••• 9911", "Corner Coffee"]);
    expect(plain(rows[1]!.textContent)).toContain("Saldo R$ 2.200,00");
    expect(plain(screen.getByTestId("statement-closing").textContent)).toBe("R$ 2.135,10");
    const totals = section.querySelector<HTMLElement>('dl[aria-label="Totais do extrato"]')!;
    expect(plain(totals.textContent)).toContain("+R$ 2.500,00");
    expect(plain(totals.textContent)).toContain("−R$ 364,90");
    expect(screen.queryByTestId("statement-pending")).not.toBeInTheDocument();
  });

  it("never renders an event type, a reference, a stream version, a correlation id or a ledger account", () => {
    const { container } = customer();
    const text = container.textContent ?? "";
    for (const internal of ["AccountOpened", "MoneyDeposited", "MoneyTransferred", "CardPurchaseAuthorized", "Salary", "seed:a:debit", correlation, "2010", "1010", "Depósitos de clientes", "Versão do fluxo", "v01", other]) {
      expect(text).not.toContain(internal);
    }
  });

  it("says how many movements are still on their way when the stream is ahead of the projection", () => {
    customer(5);
    expect(screen.getByTestId("statement-pending")).toHaveTextContent("Mais 2 movimentações ainda estão chegando a este extrato. O saldo no topo já conta com elas.");
  });
});

describe("AccountStatement, the technical version", () => {
  it("shows one block per stream version with its postings, the stamp and the totals", () => {
    technical({ entries, failed: false });
    const blocks = screen.getAllByTestId("statement-block");
    expect(blocks.map((b) => [b.dataset.revision, b.dataset.state])).toEqual([["0", "no-postings"], ["1", "checked"], ["2", "checked"], ["3", "checked"]]);
    expect(within(blocks[1]!).getByText("MoneyDeposited")).toBeInTheDocument();
    expect(within(blocks[1]!).getByTestId("journal-stamp")).toHaveTextContent("Fecha");
    expect(within(blocks[1]!).getByText(correlation)).toBeInTheDocument();
    expect(within(blocks[0]!).getByTestId("statement-block-state")).toHaveTextContent("Sem partidas");
    expect(plain(screen.getByTestId("statement-debits").textContent)).toBe("R$ 2.864,90");
    expect(plain(screen.getByTestId("statement-credits").textContent)).toBe("R$ 2.864,90");
    expect(screen.getByTestId("journal-tally")).toHaveTextContent("3 de 3 lançamentos fecham");
  });

  it("names the problem of an entry that does not balance", () => {
    const broken = [entries[0]!, entryOf(lines[2]!, [own(300, 0), counter("2040", "Compensação de transferências", 0, 299.99)]), entries[2]!];
    technical({ entries: broken, failed: false });
    const block = screen.getAllByTestId("statement-block")[2]!;
    expect(within(block).getByTestId("journal-stamp")).toHaveTextContent("Não confere");
    expect(plain(within(block).getByTestId("statement-block-problem").textContent)).toBe("Débitos e créditos diferem em R$ 0,01.");
    expect(screen.getByTestId("journal-tally")).toHaveTextContent("2 de 3 lançamentos fecham");
  });

  it("says which projection is behind and offers to read the journal again", async () => {
    const reload = vi.fn();
    technical({ entries: entries.slice(0, 2), failed: false, reload }, lines, 4);
    expect(screen.getByTestId("statement-pending")).toHaveTextContent("A projeção do extrato está 1 versão atrás do fluxo.");
    expect(screen.getByTestId("journal-pending")).toHaveTextContent("1 linha que move dinheiro ainda não tem lançamento no diário");
    const pending = screen.getAllByTestId("statement-block").find((b) => b.dataset.revision === "3")!;
    expect(pending.dataset.state).toBe("journal-pending");
    await userEvent.setup().click(screen.getByRole("button", { name: "Ler o diário de novo" }));
    expect(reload).toHaveBeenCalledTimes(1);
  });

  it("shows an entry the statement has not reached yet and checks it on its own postings", () => {
    technical({ entries, failed: false }, lines.slice(0, 3), 3);
    const ahead = screen.getAllByTestId("statement-block").find((b) => b.dataset.revision === "3")!;
    expect(ahead.dataset.state).toBe("statement-pending");
    expect(within(ahead).getByTestId("statement-block-state")).toHaveTextContent("Ainda fora do extrato");
    expect(screen.getByTestId("statement-pending")).toHaveTextContent("A projeção do extrato está 1 versão atrás do fluxo.");
  });

  it("reports an entry missing below the journal's highest entry as a failed check, not as lag", () => {
    technical({ entries: [entries[0]!, entries[2]!], failed: false, reload: vi.fn() });
    const hole = screen.getAllByTestId("statement-block").find((b) => b.dataset.revision === "2")!;
    expect(hole.dataset.state).toBe("journal-gap");
    expect(within(hole).getByTestId("statement-block-state")).toHaveTextContent("Não confere");
    expect(within(hole).getByText(/isso não é atraso: o lançamento se perdeu ou foi sobrescrito/)).toBeInTheDocument();
    expect(screen.getByTestId("statement-gaps")).toHaveTextContent("1 versão do fluxo falta num lado que já passou dela.");
    expect(screen.queryByTestId("journal-pending")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Ler o diário de novo" })).not.toBeInTheDocument();
  });

  it("reports a line missing below the statement's highest line as a failed check, not as lag", () => {
    technical({ entries, failed: false }, [lines[0]!, lines[1]!, lines[3]!], 3);
    const hole = screen.getAllByTestId("statement-block").find((b) => b.dataset.revision === "2")!;
    expect(hole.dataset.state).toBe("statement-gap");
    expect(within(hole).getByTestId("statement-block-state")).toHaveTextContent("Não confere");
    expect(screen.getByTestId("statement-gaps")).toHaveTextContent("1 versão do fluxo falta");
    expect(screen.queryByTestId("statement-pending")).not.toBeInTheDocument();
  });

  it("shows lines written before they carried a stream version as not paired, with no failed check and no gap", () => {
    const legacy = lines.map((l, i) => ({ ...l, id: `${account}:legacy-${String(i).padStart(6, "0")}`, revision: null }));
    const old = entries.map((e) => ({ ...e, id: `${account}:${String(e.revision).padStart(10, "0")}` }));
    technical({ entries: old, failed: false }, legacy);
    const blocks = screen.getAllByTestId("statement-block");
    expect(blocks.filter((b) => b.dataset.state === "unpaired")).toHaveLength(6);
    expect(screen.queryAllByText("Não confere")).toHaveLength(0);
    expect(screen.queryByTestId("statement-gaps")).not.toBeInTheDocument();
    expect(screen.queryByTestId("journal-pending")).not.toBeInTheDocument();
    expect(screen.getByTestId("statement-unpaired")).toHaveTextContent("3 linhas que movem dinheiro foram gravadas antes de as linhas do extrato guardarem a versão do fluxo");
    const line = blocks.find((b) => b.dataset.state === "unpaired" && b.dataset.revision === undefined)!;
    expect(within(line).getByLabelText("Versão do fluxo não registrada nesta linha")).toHaveTextContent("v–");
    expect(within(line).getByTestId("statement-block-state")).toHaveTextContent("Sem par");
    expect(within(line).getByText(/a tela não adivinha um pela posição/)).toBeInTheDocument();
    expect(screen.getByTestId("journal-tally")).toHaveTextContent("3 de 3 lançamentos fecham");
  });

  it("shows the journal read again as busy until it answers", () => {
    technical({ failed: true, reload: vi.fn(), reloading: true });
    const button = screen.getByRole("button", { name: "Ler o diário de novo" });
    expect(button).toBeDisabled();
    expect(button).toHaveAttribute("aria-busy", "true");
  });

  it("says the journal could not be read instead of showing an empty statement", () => {
    technical({ failed: true });
    expect(screen.getByRole("alert")).toHaveTextContent("Não foi possível ler o diário agora");
    expect(screen.queryAllByTestId("statement-block")).toHaveLength(0);
  });
});

describe("AccountScreen, the Statement tab", () => {
  const id = "0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4b3a";
  const instant = () => Promise.resolve();

  it("gives a customer the customer version only, with no switch and no journal read", async () => {
    localStorage.setItem("lab.engineering", "0");
    const { api, GET } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    await userEvent.setup().click(await screen.findByRole("tab", { name: "Extrato" }));
    expect(await screen.findByTestId("statement-customer")).toBeInTheDocument();
    expect(screen.queryByRole("group", { name: "Versão do extrato" })).not.toBeInTheDocument();
    expect(GET.mock.calls.some(([path]) => String(path).endsWith("/journal"))).toBe(false);
  });

  it("opens on the technical version with engineering details on and switches to the customer one", async () => {
    localStorage.setItem("lab.engineering", "1");
    const { api, GET } = fakeAccounts(id);
    render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    const user = userEvent.setup();
    await user.click(await screen.findByRole("tab", { name: "Extrato" }));
    expect(await screen.findByTestId("statement-technical")).toBeInTheDocument();
    expect(GET.mock.calls.some(([path]) => String(path).endsWith("/journal"))).toBe(true);
    await user.click(within(screen.getByRole("group", { name: "Versão do extrato" })).getByRole("button", { name: "Cliente" }));
    expect(await screen.findByTestId("statement-customer")).toBeInTheDocument();
    localStorage.setItem("lab.engineering", "0");
  });

  it("drops the journal of the account it left when the next account's journal can't be read", async () => {
    localStorage.setItem("lab.engineering", "1");
    const second = "5e2d7c41-8a3b-4c9d-b1e2-f3a4b5c6d7e8";
    const opened = (owner: string) => ({ id: `${owner}:0`, kind: "account-opened", eventType: "AccountOpened", amount: 0, at: "2026-12-01T10:00:00Z", reference: null, revision: 0 });
    const deposit = (owner: string) => ({ id: `${owner}:1`, kind: "deposit", eventType: "MoneyDeposited", amount: 100, at: "2026-12-01T10:01:00Z", reference: null, revision: 1 });
    const posting = (accountId: string | null, debit: number, credit: number) => ({ ledger: accountId ? "2010" : "1010", ledgerName: accountId ? "Depósitos de clientes" : "Caixa e liquidação", accountId, debit, credit });
    const ok = { status: 200, ok: true, headers: new Headers() };
    const GET = vi.fn(async (path: string, init: { params: { path: { id: string } } }) => {
      const owner = init.params.path.id;
      if (path.endsWith("/ledger")) return { data: { accountId: owner, balance: 100, version: 1, currency: "BRL", holderId: owner }, response: ok };
      if (path.endsWith("/statement")) return { data: { accountId: owner, balance: 100, lines: [opened(owner), deposit(owner)] }, response: ok };
      if (path.endsWith("/journal") && owner === id) {
        const line = deposit(owner);
        return { data: { entries: [{ id: line.id, revision: 1, eventType: line.eventType, kind: line.kind, at: line.at, reference: null, postings: [posting(null, 100, 0), posting(owner, 0, 100)] }] }, response: ok };
      }
      return { error: { title: "server.error" }, response: { status: 500, ok: false, headers: new Headers() } };
    });
    const api = { accounts: { GET, POST: vi.fn() } } as unknown as Parameters<typeof AccountScreen>[0]["api"];
    const view = render(<AccountScreen api={api} id={id} wait={instant} />);
    await screen.findByTestId("balance");
    await userEvent.setup().click(await screen.findByRole("tab", { name: "Extrato" }));
    expect(await screen.findByTestId("journal-tally")).toHaveTextContent("O único lançamento fecha");
    view.rerender(<AccountScreen api={api} id={second} wait={instant} />);
    expect(await screen.findByRole("alert")).toHaveTextContent("Não foi possível ler o diário agora");
    expect(screen.queryAllByTestId("statement-block")).toHaveLength(0);
    expect(screen.queryByTestId("journal-tally")).not.toBeInTheDocument();
    localStorage.setItem("lab.engineering", "0");
  });
});

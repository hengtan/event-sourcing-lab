import { afterEach, describe, expect, it } from "vitest";
import { setLocale } from "../../lib/i18n";
import { compactMoneyParts } from "../../lib/money";
import { aggregateCashflow, dateOf, dayText, defaultIndex, MAX_MONTHS, MAX_WEEKS, netState, periodTitle, reconcile, totalsOf, weekStart, type FlowLine } from "./cashflow";

const none: ReadonlySet<string> = new Set();
const mine = new Set(["aaaaaaaa-0000-4000-8000-000000000001"]);
const line = (at: string, amount: number, extra: Partial<FlowLine> = {}): FlowLine => ({ kind: amount >= 0 ? "deposit" : "withdrawal", amount, at, reference: null, counterpartyAccountId: null, ...extra });
const opened = (at: string): FlowLine => ({ kind: "account-opened", amount: 0, at, reference: null });
const now = (iso: string) => new Date(iso);
const firstDeposit = (at: string): FlowLine => line(at, 5, { reference: "Transfer from Bank" });

const zone = (name: string) => {
  process.env.TZ = name;
};
afterEach(() => zone("UTC"));

describe("semana ISO no calendário local", () => {
  it("começa na segunda e termina no domingo, sem escorregar pelo fuso", () => {
    expect(new Date(weekStart(Date.parse("2026-10-12T00:00:00Z"))).toISOString()).toBe("2026-10-12T00:00:00.000Z");
    expect(new Date(weekStart(Date.parse("2026-10-18T23:59:59Z"))).toISOString()).toBe("2026-10-12T00:00:00.000Z");
    expect(new Date(weekStart(Date.parse("2026-10-19T00:00:00Z"))).toISOString()).toBe("2026-10-19T00:00:00.000Z");
  });

  it("agrupa o domingo à noite na semana que acabou e a segunda cedo na seguinte", () => {
    const flow = aggregateCashflow([opened("2026-10-12T09:00:00Z"), firstDeposit("2026-10-12T09:30:00Z"), line("2026-10-18T23:30:00Z", 100), line("2026-10-19T00:30:00Z", 50)], none, now("2026-10-25T12:00:00Z"));
    expect(flow.weeks.map((w) => [w.key, w.inCents])).toEqual([["2026-10-12", 10000], ["2026-10-19", 5000]]);
  });

  it("vira o ano sem partir a semana e separa os meses", () => {
    const flow = aggregateCashflow([line("2026-12-31T10:00:00Z", 100), line("2027-01-01T10:00:00Z", -40)], none, now("2027-01-10T12:00:00Z"));
    const week = flow.weeks.find((w) => w.key === "2026-12-28")!;
    expect(week.inCents).toBe(10000);
    expect(week.outCents).toBe(4000);
    expect(flow.months.map((m) => [m.key, m.inCents, m.outCents])).toEqual([["2026-12-01", 10000, 0], ["2027-01-01", 0, 4000]]);
  });

  it("zera as semanas vazias entre dois movimentos", () => {
    const flow = aggregateCashflow([line("2026-10-05T10:00:00Z", 100), line("2026-10-28T10:00:00Z", 30)], none, now("2026-10-28T12:00:00Z"));
    expect(flow.weeks.map((w) => w.inCents)).toEqual([10000, 0, 0, 3000]);
  });
});

describe("fuso do usuário", () => {
  it("domingo 23h30 em São Paulo ainda é a semana que acabou, mesmo sendo segunda 02h30 em UTC", () => {
    zone("America/Sao_Paulo");
    const flow = aggregateCashflow([line("2026-12-07T02:30:00Z", 100), line("2026-12-14T02:30:00Z", 40)], none, now("2026-12-20T12:00:00Z"));
    expect(flow.weeks.map((w) => [w.key, w.inCents])).toEqual([["2026-11-30", 10000], ["2026-12-07", 4000], ["2026-12-14", 0]]);
    expect(new Date(weekStart(Date.parse("2026-12-14T02:30:00Z"))).getDate()).toBe(7);
  });

  it("a última noite do mês fica no mês que acabou, no calendário de quem vive lá", () => {
    zone("America/Sao_Paulo");
    const flow = aggregateCashflow([line("2026-12-01T02:30:00Z", 100), line("2026-12-01T12:00:00Z", 10)], none, now("2026-12-05T12:00:00Z"));
    expect(flow.months.map((m) => [m.key, m.inCents])).toEqual([["2026-11-01", 10000], ["2026-12-01", 1000]]);
  });

  it("no fuso à frente de UTC a segunda cedo já abre a semana nova", () => {
    zone("Pacific/Kiritimati");
    const flow = aggregateCashflow([line("2026-12-06T10:00:00Z", 70), line("2026-12-06T09:00:00Z", 30)], none, now("2026-12-10T00:00:00Z"));
    expect(flow.weeks.map((w) => [w.key, w.inCents])).toEqual([["2026-11-30", 3000], ["2026-12-07", 7000]]);
  });

  it("o fim do horário de verão não desloca as semanas nem repete a chave", () => {
    zone("America/New_York");
    const flow = aggregateCashflow([line("2026-10-27T15:00:00Z", 10), line("2026-11-10T15:00:00Z", 20)], none, now("2026-11-12T12:00:00Z"));
    expect(flow.weeks.map((w) => w.key)).toEqual(["2026-10-26", "2026-11-02", "2026-11-09"]);
    expect(flow.weeks.map((w) => w.inCents)).toEqual([1000, 0, 2000]);
  });

  it("escreve as datas no calendário local, não no de UTC", () => {
    zone("America/Sao_Paulo");
    const week = aggregateCashflow([line("2026-12-07T02:30:00Z", 1)], none, now("2026-12-07T12:00:00Z")).weeks[0]!;
    expect(periodTitle(week, "pt-BR")).toBe("30 nov a 6 dez");
    expect(dayText(Date.parse("2026-12-07T02:30:00Z"), "pt-BR")).toBe("6 dez");
  });
});

describe("meses", () => {
  it("fecha fevereiro com 28 dias, e com 29 em ano bissexto, e março com 31", () => {
    const flow = aggregateCashflow([line("2027-02-10T10:00:00Z", 100), line("2027-03-31T23:59:00Z", 10)], none, now("2027-03-31T23:59:30Z"));
    const [feb, mar] = flow.months;
    expect(new Date(feb!.endMs).toISOString().slice(0, 10)).toBe("2027-02-28");
    expect(new Date(mar!.endMs).toISOString().slice(0, 10)).toBe("2027-03-31");
    const leap = aggregateCashflow([line("2028-02-10T10:00:00Z", 100)], none, now("2028-03-02T00:00:00Z"));
    expect(new Date(leap.months[0]!.endMs).toISOString().slice(0, 10)).toBe("2028-02-29");
  });

  it("a soma dos meses é igual à soma das semanas quando nada foi cortado", () => {
    const lines = [line("2026-09-29T10:00:00Z", 120), line("2026-10-01T10:00:00Z", -35.5), line("2026-10-31T22:00:00Z", 9.99), line("2026-11-02T10:00:00Z", -1)];
    const flow = aggregateCashflow(lines, none, now("2026-11-05T10:00:00Z"));
    expect(totalsOf(flow.weeks)).toEqual(totalsOf(flow.months));
  });
});

describe("parcial", () => {
  it("marca a semana em curso e a primeira, quando a conta nasceu no meio dela", () => {
    const flow = aggregateCashflow([opened("2026-10-14T09:00:00Z"), line("2026-10-15T10:00:00Z", 100)], none, now("2026-10-28T12:00:00Z"));
    expect(flow.weeks.map((w) => w.partial)).toEqual([true, false, true]);
    expect(flow.weeks[flow.weeks.length - 1]!.partial).toBe(true);
    expect(flow.months[0]!.partial).toBe(true);
  });

  it("uma semana inteira e já passada não é parcial", () => {
    const flow = aggregateCashflow([opened("2026-10-12T00:00:00Z"), line("2026-10-13T10:00:00Z", 100)], none, now("2026-10-26T12:00:00Z"));
    expect(flow.weeks[0]!.partial).toBe(false);
    expect(flow.weeks[1]!.partial).toBe(false);
    expect(flow.weeks[2]!.partial).toBe(true);
  });

  it("o domingo de hoje ainda é semana em curso", () => {
    const flow = aggregateCashflow([opened("2026-10-12T00:00:00Z"), line("2026-10-13T10:00:00Z", 100)], none, now("2026-10-18T23:00:00Z"));
    expect(flow.weeks[0]!.partial).toBe(true);
  });
});

describe("conta sem movimento e um só evento", () => {
  it("sem nenhuma linha, devolve vazio", () => {
    const flow = aggregateCashflow([], none, now("2026-10-12T00:00:00Z"));
    expect(flow.empty).toBe(true);
    expect(flow.weeks).toEqual([]);
  });

  it("só com a abertura da conta, é vazio mas tem a semana atual zerada", () => {
    const flow = aggregateCashflow([opened("2026-10-12T10:00:00Z")], none, now("2026-10-12T12:00:00Z"));
    expect(flow.empty).toBe(true);
    expect(flow.weeks).toHaveLength(1);
    expect(flow.reconciliation).toMatchObject({ inCents: 0, outCents: 0, balanceCents: 0 });
  });

  it("um só depósito vira uma entrada e nenhuma saída", () => {
    const flow = aggregateCashflow([line("2026-10-14T10:00:00Z", 250.5)], none, now("2026-10-14T12:00:00Z"));
    expect(flow.empty).toBe(false);
    expect(flow.weeks).toHaveLength(1);
    expect(flow.weeks[0]).toMatchObject({ inCents: 25050, outCents: 0, netCents: 25050, inCount: 1, outCount: 0 });
  });
});

describe("regra do que é entrada e saída", () => {
  const transferOut = (at: string, amount: number, to: string, ref = "seed:1:debit"): FlowLine => ({ kind: "transfer-out", amount: -amount, at, reference: ref, counterpartyAccountId: to });
  const credit = (at: string, amount: number, from: string): FlowLine => ({ kind: "deposit", amount, at, reference: "seed:2:credit", counterpartyAccountId: from });

  it("ignora transferências entre as próprias contas, nos dois sentidos, e conta as de outras pessoas", () => {
    const lines = [
      opened("2026-10-12T09:00:00Z"),
      line("2026-10-13T10:00:00Z", 1640, { reference: "Transfer from Bank of America" }),
      transferOut("2026-10-14T10:00:00Z", 600, "AAAAAAAA-0000-4000-8000-000000000001"),
      credit("2026-10-15T10:00:00Z", 200, "aaaaaaaa-0000-4000-8000-000000000001"),
      transferOut("2026-10-16T10:00:00Z", 45, "bbbbbbbb-0000-4000-8000-000000000002", "seed:3:debit"),
      credit("2026-10-17T10:00:00Z", 30, "bbbbbbbb-0000-4000-8000-000000000002"),
    ];
    const flow = aggregateCashflow(lines, mine, now("2026-10-20T10:00:00Z"));
    expect(flow.reconciliation).toMatchObject({ inCents: 3000, outCents: 4500, internalCents: -60000 + 20000, internalCount: 2, openingCents: 164000, openingCount: 1 });
  });

  it("sem saber quais são as próprias contas, conta tudo (e o chamador avisa)", () => {
    const lines = [transferOut("2026-10-14T10:00:00Z", 600, "aaaaaaaa-0000-4000-8000-000000000001")];
    expect(aggregateCashflow(lines, none, now("2026-10-20T10:00:00Z")).reconciliation.outCents).toBe(60000);
  });

  it("uma transferência desfeita não é saída nem entrada: some o débito e o estorno", () => {
    const lines = [
      line("2026-10-13T10:00:00Z", 500),
      transferOut("2026-10-14T10:00:00Z", 20, "cccccccc-0000-4000-8000-000000000003", "abc:debit-source:debit"),
      { kind: "deposit", amount: 20, at: "2026-10-14T10:00:03Z", reference: "abc:debit-source:refund", counterpartyAccountId: null },
    ];
    const r = reconcile(lines, none);
    expect(r).toMatchObject({ inCents: 50000, outCents: 0, reversedCents: 0, reversedCount: 2, balanceCents: 50000 });
  });

  it("um débito sem estorno continua sendo saída", () => {
    const lines = [line("2026-10-13T10:00:00Z", 500), transferOut("2026-10-14T10:00:00Z", 20, "cccccccc-0000-4000-8000-000000000003", "abc:debit-source:debit")];
    expect(reconcile(lines, none)).toMatchObject({ outCents: 2000, reversedCount: 0 });
  });

  it("entradas menos saídas mais o que passou entre as contas fecha com o saldo", () => {
    const lines = [
      opened("2026-10-12T09:00:00Z"),
      line("2026-10-13T10:00:00Z", 1640.1),
      line("2026-10-14T10:00:00Z", -15.49, { kind: "card-purchase" }),
      transferOut("2026-10-18T10:00:00Z", 600, "aaaaaaaa-0000-4000-8000-000000000001"),
      credit("2026-10-19T10:00:00Z", 75.25, "bbbbbbbb-0000-4000-8000-000000000002"),
      transferOut("2026-10-20T10:00:00Z", 20, "cccccccc-0000-4000-8000-000000000003", "x:debit-source:debit"),
      { kind: "deposit", amount: 20, at: "2026-10-20T10:00:02Z", reference: "x:debit-source:refund", counterpartyAccountId: null },
    ];
    const r = reconcile(lines, mine);
    expect(r.inCents - r.outCents + r.internalCents + r.reversedCents + r.openingCents).toBe(r.balanceCents);
    expect(r.openingCents).toBe(164010);
    expect(r.balanceCents).toBe(Math.round((1640.1 - 15.49 - 600 + 75.25) * 100));
  });

  it("só conta centavos inteiros: 0,1 + 0,2 não vira 0,30000000000000004", () => {
    const flow = aggregateCashflow([line("2026-10-14T10:00:00Z", 0.1), line("2026-10-14T11:00:00Z", 0.2)], none, now("2026-10-14T12:00:00Z"));
    expect(flow.weeks[0]!.inCents).toBe(30);
  });

  it("aguenta valores grandes sem perder centavo", () => {
    const flow = aggregateCashflow([line("2026-10-14T10:00:00Z", 9_999_999_999.99), line("2026-10-15T10:00:00Z", -1_234_567_890.12)], none, now("2026-10-16T12:00:00Z"));
    expect(flow.weeks[0]).toMatchObject({ inCents: 999_999_999_999, outCents: 123_456_789_012, netCents: 876_543_210_987 });
    expect(Number.isSafeInteger(flow.weeks[0]!.inCents)).toBe(true);
  });
});

describe("saldo de abertura", () => {
  const bank = (at: string, amount = 1640) => line(at, amount, { reference: "Transfer from Bank of America" });

  it("o primeiro depósito depois da abertura é saldo inicial: fica fora das entradas e aparece na conciliação", () => {
    const flow = aggregateCashflow([opened("2026-10-12T09:00:00Z"), bank("2026-10-13T10:00:00Z"), line("2026-10-14T10:00:00Z", 100)], none, now("2026-10-20T10:00:00Z"));
    expect(flow.reconciliation).toMatchObject({ inCents: 10000, openingCents: 164000, openingCount: 1, balanceCents: 174000 });
    expect(totalsOf(flow.weeks)).toEqual({ inCents: 10000, outCents: 0, netCents: 10000 });
    expect(flow.empty).toBe(false);
  });

  it("só o primeiro depósito conta como abertura, o seguinte é entrada", () => {
    const flow = aggregateCashflow([opened("2026-10-12T09:00:00Z"), bank("2026-10-13T10:00:00Z"), bank("2026-10-14T10:00:00Z", 50)], none, now("2026-10-20T10:00:00Z"));
    expect(flow.reconciliation).toMatchObject({ inCents: 5000, openingCents: 164000, openingCount: 1 });
  });

  it("uma conta que só recebeu o depósito de abertura não tem entrada nem saída", () => {
    const flow = aggregateCashflow([opened("2026-10-12T09:00:00Z"), bank("2026-10-12T09:05:00Z")], none, now("2026-10-12T12:00:00Z"));
    expect(flow.empty).toBe(true);
    expect(flow.reconciliation.openingCents).toBe(164000);
  });

  it("se o primeiro movimento é uma compra, nenhum depósito virá a ser abertura", () => {
    const flow = aggregateCashflow([opened("2026-10-12T09:00:00Z"), line("2026-10-12T10:00:00Z", -5, { kind: "card-purchase" }), bank("2026-10-13T10:00:00Z")], none, now("2026-10-20T10:00:00Z"));
    expect(flow.reconciliation).toMatchObject({ inCents: 164000, outCents: 500, openingCount: 0 });
  });

  it("um crédito de transferência não é abertura", () => {
    const credit = line("2026-10-13T10:00:00Z", 300, { reference: "seed:1:credit", counterpartyAccountId: "bbbbbbbb-0000-4000-8000-000000000002" });
    const flow = aggregateCashflow([opened("2026-10-12T09:00:00Z"), credit], none, now("2026-10-20T10:00:00Z"));
    expect(flow.reconciliation).toMatchObject({ inCents: 30000, openingCount: 0 });
  });

  it("a conciliação guarda a referência e a data do depósito tratado como abertura", () => {
    const flow = aggregateCashflow([opened("2026-10-12T09:00:00Z"), bank("2026-10-13T10:00:00Z")], none, now("2026-10-20T10:00:00Z"));
    expect(flow.reconciliation.openingReference).toBe("Transfer from Bank of America");
    expect(flow.reconciliation.openingMs).toBe(Date.parse("2026-10-13T10:00:00Z"));
  });

  it("a linha de abertura sem valor, num domingo à noite a oeste de UTC, não cria semana vazia nem muda o começo", () => {
    zone("America/Sao_Paulo");
    const lines = [opened("2026-10-12T01:00:00Z"), bank("2026-10-13T13:00:00Z", 4200), line("2026-10-14T13:00:00Z", 100)];
    const flow = aggregateCashflow(lines, none, now("2026-10-20T15:00:00Z"));
    expect(flow.weeks[0]!.startMs).toBe(new Date(2026, 9, 12).getTime());
    expect(flow.firstMs).toBe(Date.parse("2026-10-13T13:00:00Z"));
    expect(flow.weeks).toHaveLength(2);
  });

  it("sem a linha de abertura no extrato, não adivinha: tudo é entrada", () => {
    const flow = aggregateCashflow([bank("2026-10-13T10:00:00Z")], none, now("2026-10-20T10:00:00Z"));
    expect(flow.reconciliation).toMatchObject({ inCents: 164000, openingCount: 0 });
  });
});

describe("janela exibida", () => {
  it("mostra só as últimas 13 semanas e 12 meses, mas a conciliação olha o histórico inteiro", () => {
    const lines: FlowLine[] = [];
    for (let i = 0; i < 40; i++) lines.push(line(new Date(Date.parse("2026-01-05T10:00:00Z") + i * 7 * 86_400_000).toISOString(), 10));
    const flow = aggregateCashflow(lines, none, now("2026-10-13T10:00:00Z"));
    expect(flow.weeks).toHaveLength(MAX_WEEKS);
    expect(flow.months.length).toBeLessThanOrEqual(MAX_MONTHS);
    expect(flow.reconciliation.inCents).toBe(40 * 1000);
  });

  it("escolhe por padrão a última semana completa com movimento", () => {
    const flow = aggregateCashflow([opened("2026-10-12T00:00:00Z"), firstDeposit("2026-10-12T08:00:00Z"), line("2026-10-13T10:00:00Z", 100), line("2026-10-27T10:00:00Z", 9)], none, now("2026-10-28T10:00:00Z"));
    expect(flow.weeks.map((w) => w.partial)).toEqual([false, false, true]);
    expect(defaultIndex(flow.weeks)).toBe(0);
    expect(defaultIndex([])).toBe(0);
    const onlyPartial = aggregateCashflow([line("2026-10-14T10:00:00Z", 100)], none, now("2026-10-16T10:00:00Z"));
    expect(defaultIndex(onlyPartial.weeks)).toBe(0);
    const quietEnd = aggregateCashflow([line("2026-10-07T10:00:00Z", 100)], none, now("2026-10-28T10:00:00Z"));
    expect(defaultIndex(quietEnd.weeks)).toBe(0);
  });
});

describe("rótulos", () => {
  it("o valor curto do eixo e do líquido leva o símbolo à parte, em maiúscula no inglês", () => {
    const text = (cents: number, currency: string) => compactMoneyParts(cents / 100, currency).map((p) => p.text).join("").replace(/\u00a0/g, " ");
    expect(text(190_500, "BRL")).toBe("R$ 1,9 mil");
    expect(text(30_000, "BRL")).toBe("R$ 300");
    expect(text(0, "BRL")).toBe("R$ 0");
    expect(text(51_275, "BRL")).toBe("R$ 513");
    expect(text(37_570, "BRL")).toBe("R$ 376");
    expect(text(99_950, "BRL")).toBe("R$ 1 mil");
    expect(text(15_000_000, "BRL")).toBe("R$ 150 mil");
    setLocale("en");
    expect(text(190_500, "USD")).toBe("$1.9K");
    expect(text(300_000, "USD")).toBe("$3K");
    expect(text(0, "USD")).toBe("$0");
    expect(text(1_250_000, "GBP")).toBe("£12.5K");
    expect(text(4_200_000_000, "USD")).toBe("$42M");
  });

  it("separa o símbolo da moeda do número, com lado e espaço, para o mesmo desenho do dinheiro inteiro", () => {
    const pt = compactMoneyParts(1500, "BRL");
    expect(pt[0]).toMatchObject({ kind: "currency", side: "pre", spaced: true });
    expect(pt.filter((p) => p.kind === "currency")).toHaveLength(1);
    setLocale("en");
    const en = compactMoneyParts(1500, "USD");
    expect(en[0]).toMatchObject({ kind: "currency", side: "pre" });
    expect(en[0]!.spaced).toBe(false);
    expect(en.slice(1).every((p) => p.kind === "plain")).toBe(true);
  });

  it("escreve o intervalo da semana por idioma e por região", () => {
    const week = (iso: string) => aggregateCashflow([line(`${iso}T10:00:00Z`, 1)], none, now(`${iso}T12:00:00Z`.replace(/^(\d+)-(\d+)-(\d+)/, (_, y, m, d) => new Date(Date.UTC(+y, +m - 1, +d + 14)).toISOString().slice(0, 10)))).weeks[0]!;
    expect(periodTitle(week("2026-10-14"), "pt-BR")).toBe("12 a 18 out");
    expect(periodTitle(week("2026-10-30"), "pt-BR")).toBe("26 out a 1 nov");
    setLocale("en");
    expect(periodTitle(week("2026-10-14"), "en-US")).toBe("Oct 12 to 18");
    expect(periodTitle(week("2026-10-14"), "en-GB")).toBe("12 to 18 Oct");
    expect(periodTitle(week("2026-10-30"), "en-US")).toBe("Oct 26 to Nov 1");
    expect(dayText(Date.UTC(2026, 11, 7), "pt-BR")).toBe("7 dez");
    expect(dayText(Date.UTC(2026, 11, 7), "en-US")).toBe("Dec 7");
  });

  it("a semana em andamento diz até que dia vai, nunca um dia que ainda não chegou", () => {
    const flow = aggregateCashflow([line("2026-12-08T10:00:00Z", 1)], none, now("2026-12-12T12:00:00Z"));
    const current = flow.weeks[flow.weeks.length - 1]!;
    expect(current.ongoing).toBe(true);
    expect(periodTitle(current, "pt-BR")).toBe("7 até 12 dez");
    setLocale("en");
    expect(periodTitle(current, "en-US")).toBe("Dec 7 through 12");
    expect(periodTitle(current, "en-GB")).toBe("7 through 12 Dec");
  });

  it("no último dia da semana ela ainda não terminou, mas o fim é hoje e o texto usa 'a'", () => {
    const flow = aggregateCashflow([line("2026-12-08T10:00:00Z", 1)], none, now("2026-12-13T12:00:00Z"));
    const current = flow.weeks[flow.weeks.length - 1]!;
    expect(current.ongoing).toBe(true);
    setLocale("en");
    expect(periodTitle(current, "en-US")).toBe("Dec 7 to 13");
  });

  it("a semana que cruza o Ano Novo mostra os dois anos", () => {
    const flow = aggregateCashflow([line("2026-12-30T10:00:00Z", 1)], none, now("2027-01-20T12:00:00Z"));
    const crossing = flow.weeks.find((w) => w.key === "2026-12-28")!;
    expect(periodTitle(crossing, "pt-BR")).toBe("28 dez 2026 a 3 jan 2027");
    setLocale("en");
    expect(periodTitle(crossing, "en-US")).toBe("Dec 28, 2026 to Jan 3, 2027");
  });

  it("escreve o mês por extenso com a primeira letra maiúscula", () => {
    const month = aggregateCashflow([line("2026-10-14T10:00:00Z", 1)], none, now("2026-10-20T12:00:00Z")).months[0]!;
    expect(periodTitle(month, "pt-BR")).toBe("Outubro de 2026");
    expect(periodTitle(month, "en-US")).toBe("October 2026");
  });
});

describe("estado do líquido", () => {
  it("tem três estados e o zero exato não é sobra nem falta", () => {
    expect(netState(1)).toBe("surplus");
    expect(netState(-1)).toBe("shortfall");
    expect(netState(0)).toBe("even");
  });

  it("uma semana sem movimento fica em zero e empata", () => {
    const flow = aggregateCashflow([line("2026-10-05T10:00:00Z", 100), line("2026-10-28T10:00:00Z", 30)], none, now("2026-10-28T12:00:00Z"));
    expect(flow.weeks.map((w) => netState(w.netCents))).toEqual(["surplus", "even", "even", "surplus"]);
  });

  it("entrada igual à saída empata", () => {
    const flow = aggregateCashflow([line("2026-10-14T10:00:00Z", 80), line("2026-10-15T10:00:00Z", -80)], none, now("2026-10-16T12:00:00Z"));
    expect(netState(flow.weeks[0]!.netCents)).toBe("even");
    expect(flow.weeks[0]).toMatchObject({ inCents: 8000, outCents: 8000 });
  });
});

describe("limites do histórico", () => {
  it("aguenta mais de cem mil lançamentos sem estourar a pilha", () => {
    const many = Array.from({ length: 200_000 }, (_, i) => line(new Date(Date.UTC(2026, 9, 1) + i * 60_000).toISOString(), i % 2 === 0 ? 1 : -1));
    const flow = aggregateCashflow(many, none, now("2026-12-12T12:00:00Z"));
    expect(flow.empty).toBe(false);
    expect(flow.reconciliation.inCents).toBe(100_000 * 100);
  });

  it("um lançamento sem data válida entra na conta de fechamento, não cai em semana nenhuma e é contado", () => {
    const flow = aggregateCashflow([line("2026-10-14T10:00:00Z", 100), line("not a date", 40)], none, now("2026-10-20T12:00:00Z"));
    expect(flow.undated).toBe(1);
    expect(flow.reconciliation.inCents).toBe(14000);
    expect(totalsOf(flow.weeks).inCents).toBe(10000);
    expect(flow.reconciliation.balanceCents).toBe(14000);
  });

  it("movimento antigo demais para as 13 semanas deixa a janela quieta, e não a conta vazia", () => {
    const flow = aggregateCashflow([line("2025-10-05T10:00:00Z", 100), line("2025-10-06T10:00:00Z", -20)], none, now("2026-12-12T12:00:00Z"));
    expect(flow.empty).toBe(false);
    expect(flow.weeks).toHaveLength(MAX_WEEKS);
    expect(flow.quiet.week).toBe(true);
    expect(flow.quiet.month).toBe(true);
    expect(totalsOf(flow.weeks)).toEqual({ inCents: 0, outCents: 0, netCents: 0 });
    expect(flow.reconciliation).toMatchObject({ inCents: 10000, outCents: 2000 });
  });

  it("com movimento dentro da janela ela não é quieta", () => {
    const flow = aggregateCashflow([line("2026-12-08T10:00:00Z", 100)], none, now("2026-12-12T12:00:00Z"));
    expect(flow.quiet).toEqual({ week: false, month: false });
  });

  it("só a semana ou o mês em andamento é pontilhado, o começo no meio do período fica só marcado", () => {
    const flow = aggregateCashflow([opened("2026-10-12T10:00:00Z"), line("2026-10-14T10:00:00Z", 100), line("2026-11-14T10:00:00Z", 50), line("2026-12-02T10:00:00Z", 10)], none, now("2026-12-12T12:00:00Z"));
    expect(flow.months.map((m) => [m.partial, m.ongoing])).toEqual([[true, false], [false, false], [true, true]]);
  });
});

describe("datas fora do possível não travam nem deslocam a janela", () => {
  it("uma data de ano 99999 vira sem data, não gera milhares de semanas e roda em menos de 50 ms", () => {
    const lines = [opened("2026-10-12T09:00:00Z"), firstDeposit("2026-10-12T09:30:00Z"), line("2026-10-20T10:00:00Z", 100), line("+099999-12-31T00:00:00Z", 77)];
    const started = performance.now();
    const flow = aggregateCashflow(lines, none, now("2026-10-28T12:00:00Z"));
    expect(performance.now() - started).toBeLessThan(50);
    expect(flow.undated).toBe(1);
    expect(flow.weeks.length).toBeLessThanOrEqual(MAX_WEEKS);
    expect(flow.weeks[flow.weeks.length - 1]!.ongoing).toBe(true);
    expect(flow.reconciliation.lastMs).toBe(Date.parse("2026-10-20T10:00:00Z"));
    expect(flow.reconciliation.balanceCents).toBe(10000 + 500 + 7700);
  });

  it("vale também com o fuso mais adiantado do mundo", () => {
    zone("Pacific/Kiritimati");
    const started = performance.now();
    const flow = aggregateCashflow([line("2026-10-20T10:00:00Z", 100), line("+099999-12-31T00:00:00Z", 77)], none, now("2026-10-28T12:00:00Z"));
    expect(performance.now() - started).toBeLessThan(50);
    expect(flow.undated).toBe(1);
  });

  it("antes do ano 2000 e mais de um dia no futuro contam como sem data, e um dia de folga ainda vale", () => {
    const at = Date.parse("2026-10-28T12:00:00Z");
    expect(dateOf("1970-01-01T00:00:00Z", at)).toBeUndefined();
    expect(dateOf("1999-12-31T23:59:59Z", at)).toBeUndefined();
    expect(dateOf("2000-01-01T00:00:00Z", at)).toBe(Date.UTC(2000, 0, 1));
    expect(dateOf("2026-10-29T11:59:59Z", at)).toBeDefined();
    expect(dateOf("2026-10-29T12:00:01Z", at)).toBeUndefined();
    expect(dateOf("garbage", at)).toBeUndefined();
  });

  it("monta só as últimas 13 semanas e 12 meses mesmo com cinco anos de história, sem perder a semana parcial do fim", () => {
    const flow = aggregateCashflow([line("2021-01-05T10:00:00Z", 10), line("2026-10-20T10:00:00Z", 100)], none, now("2026-10-28T12:00:00Z"));
    expect(flow.weeks).toHaveLength(MAX_WEEKS);
    expect(flow.months).toHaveLength(MAX_MONTHS);
    expect(flow.weeks[0]!.partial).toBe(false);
    expect(flow.weeks[MAX_WEEKS - 1]!.ongoing).toBe(true);
    expect(flow.months[MAX_MONTHS - 1]!.key).toBe("2026-10-01");
    expect(flow.months[0]!.key).toBe("2025-11-01");
  });

  it("uma data impossível não mexe no 'primeiro dia' da conta: a primeira semana continua parcial", () => {
    const flow = aggregateCashflow([line("2026-10-14T10:00:00Z", 100), line("1970-01-01T00:00:00Z", 5)], none, now("2026-10-20T12:00:00Z"));
    expect(flow.weeks[0]!.partial).toBe(true);
    expect(flow.undated).toBe(1);
  });
});

describe("abertura da conta não depende da ordem do array", () => {
  it("usa a revisão para achar o primeiro depósito depois de account-opened", () => {
    const base = [{ ...opened("2026-10-12T09:00:00Z"), revision: 0 }, { ...firstDeposit("2026-10-12T09:30:00Z"), revision: 1 }, { ...line("2026-10-13T10:00:00Z", 100), revision: 2 }];
    const shuffled = [base[2]!, base[0]!, base[1]!];
    const a = aggregateCashflow(base, none, now("2026-10-20T12:00:00Z")).reconciliation;
    const b = aggregateCashflow(shuffled, none, now("2026-10-20T12:00:00Z")).reconciliation;
    expect(b).toEqual(a);
    expect(b.openingCents).toBe(500);
    expect(b.inCents).toBe(10000);
  });

  it("sem revisão em todas as linhas, mantém a ordem recebida", () => {
    const lines = [{ ...opened("2026-10-12T09:00:00Z"), revision: 0 }, firstDeposit("2026-10-12T09:30:00Z"), line("2026-10-13T10:00:00Z", 100)];
    expect(aggregateCashflow(lines, none, now("2026-10-20T12:00:00Z")).reconciliation.openingCents).toBe(500);
  });
});

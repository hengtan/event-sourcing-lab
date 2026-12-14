import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { parseRoute } from "../../App";
import { setLocale } from "../../lib/i18n";
import type { AccountsApi } from "../../lib/lab";
import { AnalyticsScreen } from "./AnalyticsScreen";
import { barsOf, isTenantAdmin, niceMax, toMajor, type Movement, type Series } from "./model";

const movement = (type: string, count: number, totalMinor: number, priorCount: number | null, priorTotalMinor: number | null): Movement => ({
  type,
  count,
  totalMinor,
  priorCount,
  priorTotalMinor,
  countDelta: priorCount === null ? null : count - priorCount,
  totalDeltaMinor: priorTotalMinor === null ? null : totalMinor - priorTotalMinor,
  totalChangeBasisPoints: priorTotalMinor ? Math.trunc(((totalMinor - priorTotalMinor) * 10_000) / priorTotalMinor) : null,
});

const types = ["deposit", "withdrawal", "card", "transfer-in", "transfer-out", "transfer-reversal"];
const week = (w: string, start: string, deposit: Movement, card: Movement, priorWeek: string | null) => ({
  week: w,
  start,
  priorWeek,
  movements: types.map((t) => (t === "deposit" ? deposit : t === "card" ? card : movement(t, 0, 0, priorWeek ? 0 : null, priorWeek ? 0 : null))),
});

const series: Series = {
  tenantId: "br",
  currency: "BRL",
  exponent: 2,
  from: "2026-W52",
  to: "2026-W53",
  lastMovementAt: "2026-12-30T12:00:00Z",
  types,
  weeks: [
    week("2026-W52", "2026-12-21", movement("deposit", 2, 20_000, 1, 10_000), movement("card", 1, 1_234, 0, 0), "2025-W52"),
    week("2026-W53", "2026-12-28", movement("deposit", 1, 1_000, null, null), movement("card", 0, 0, null, null), null),
  ],
  totals: [movement("deposit", 3, 21_000, 1, 10_000), movement("card", 1, 1_234, 0, 0)],
};

function fakeAnalytics(data: Series | null = series) {
  const GET = vi.fn(async () =>
    data ? { data, error: undefined, response: new Response() } : { data: undefined, error: { title: "Forbidden", status: 403 }, response: new Response() });
  return { api: { accounts: { GET } } as unknown as AccountsApi, GET };
}

describe("analytics model", () => {
  it("only an admin with a tenant claim is a tenant admin", () => {
    expect(isTenantAdmin({ roles: ["admin"], tenant: "br" })).toBe(true);
    expect(isTenantAdmin({ roles: ["admin"] })).toBe(false);
    expect(isTenantAdmin({ roles: ["operator"], tenant: "br" })).toBe(false);
    expect(isTenantAdmin({ roles: ["customer"], tenant: "br" })).toBe(false);
  });

  it("reads minor units with the currency exponent and keeps a missing prior week apart from a zero", () => {
    expect(toMajor(1_234, 2)).toBe(12.34);
    expect(toMajor(1_500, 0)).toBe(1_500);
    const bars = barsOf(series, "deposit", "total");
    expect(bars.map((b) => [b.week, b.now, b.prior])).toEqual([["2026-W52", 20_000, 10_000], ["2026-W53", 1_000, null]]);
    expect(barsOf(series, "card", "count").map((b) => b.prior)).toEqual([0, null]);
  });

  it("rounds the axis up to a readable step", () => {
    expect(niceMax(0)).toBe(1);
    expect(niceMax(20_000)).toBe(20_000);
    expect(niceMax(21_000)).toBe(25_000);
    expect(niceMax(3)).toBe(5);
  });

  it("routes #/analytics", () => {
    expect(parseRoute("#/analytics")).toEqual({ page: "analytics" });
  });
});

describe("AnalyticsScreen", () => {
  it("tells anyone who is not a tenant admin that the area is not theirs and never calls the service", () => {
    const { api, GET } = fakeAnalytics();
    render(<AnalyticsScreen api={api} tenantAdmin={false} />);
    expect(screen.getByText("Esta área é para quem administra o tenant.")).toBeInTheDocument();
    expect(GET).not.toHaveBeenCalled();
  });

  it("shows the weekly series in money, says when no week is comparable, and switches type and measure", async () => {
    const { api, GET } = fakeAnalytics();
    render(<AnalyticsScreen api={api} tenantAdmin />);
    const table = await screen.findByTestId("analytics-table");
    expect(GET).toHaveBeenCalledWith("/tenant-admin/analytics", expect.anything());

    const rows = within(table).getAllByRole("row");
    expect(rows[1]).toHaveTextContent("2026-W52");
    expect(rows[1]).toHaveTextContent(/R\$\s200,00/);
    expect(rows[1]).toHaveTextContent(/R\$\s100,00/);
    expect(rows[1]).toHaveTextContent("+100%");
    expect(rows[2]).toHaveTextContent("Sem semana comparável");
    expect(screen.getByTestId("bar-prior-2026-W52")).toBeInTheDocument();
    expect(screen.queryByTestId("bar-prior-2026-W53")).not.toBeInTheDocument();
    expect(screen.getByRole("img", { name: /Depósitos por semana/ })).toBeInTheDocument();
    expect(screen.getByTestId("analytics-freshness")).toHaveTextContent("projeção");

    const user = userEvent.setup();
    await user.click(within(screen.getByRole("group", { name: "Tipo de movimentação" })).getByRole("button", { name: "Cartão" }));
    expect(within(screen.getByTestId("analytics-table")).getAllByRole("row")[1]).toHaveTextContent(/R\$\s12,34/);
    expect(within(screen.getByTestId("analytics-table")).getAllByRole("row")[1]).toHaveTextContent("Nada no ano anterior");

    await user.click(within(screen.getByRole("group", { name: "Medida" })).getByRole("button", { name: "Quantidade" }));
    const counted = within(screen.getByTestId("analytics-table")).getAllByRole("row")[1]!;
    expect(within(counted).getAllByRole("cell")[0]).toHaveTextContent(/^1$/);
  });

  it("speaks English too", async () => {
    setLocale("en");
    const { api } = fakeAnalytics();
    render(<AnalyticsScreen api={api} tenantAdmin />);
    expect(await screen.findByRole("heading", { name: "Tenant analytics" })).toBeInTheDocument();
    expect(within(screen.getByTestId("analytics-table")).getAllByRole("row")[2]).toHaveTextContent("No comparable week");
  });

  it("shows the error and offers to try again", async () => {
    const { api } = fakeAnalytics(null);
    render(<AnalyticsScreen api={api} tenantAdmin />);
    expect(await screen.findByRole("alert")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Tentar de novo" })).toBeInTheDocument();
  });
});

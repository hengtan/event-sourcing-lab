import { useCallback, useEffect, useState } from "react";
import { explain, messageFor } from "../../lib/errors";
import { intlLocale, t, type Key } from "../../lib/i18n";
import type { AccountsApi } from "../../lib/lab";
import { formatMoney } from "../../lib/money";
import { Button, Card, CardBody, CardHeader, Notice, PageHeader, Segmented, Skeleton, StatStrip } from "../../ui";
import { useWidth } from "../account/BalanceChart";
import { barsOf, changeRatio, minorToDecimal, MOVEMENT_TYPES, movementOf, niceMax, toMajor, type Bar, type Metric, type MovementType, type Series } from "./model";

const TYPE_KEY: Record<MovementType, Key> = {
  deposit: "analytics.type.deposit",
  withdrawal: "analytics.type.withdrawal",
  card: "analytics.type.card",
  "transfer-in": "analytics.type.transferIn",
  "transfer-out": "analytics.type.transferOut",
  "transfer-reversal": "analytics.type.transferReversal",
};

const PLOT_H = 220;
const LEFT = 72;
const TOP = 12;

function axisText(value: number, metric: Metric, series: Series): string {
  return metric === "total" ? formatMoney(toMajor(value, series.exponent), series.currency) : String(value);
}

const formatDecimal = (format: Intl.NumberFormat, decimal: string): string => (format.format as unknown as (value: string) => string)(decimal);

function valueText(exact: string, metric: Metric, series: Series): string {
  const locale = intlLocale(series.currency);
  return metric === "total"
    ? formatDecimal(new Intl.NumberFormat(locale, { style: "currency", currency: series.currency }), minorToDecimal(exact, series.exponent))
    : formatDecimal(new Intl.NumberFormat(locale), exact);
}

function changeText(now: string, prior: string | null): string {
  if (prior === null) return t("analytics.noComparable");
  const ratio = changeRatio(now, prior);
  if (ratio === null) return BigInt(now) === 0n ? t("analytics.flat") : t("analytics.newThisYear");
  const sign = ratio > 0 ? "+" : ratio < 0 ? "−" : "";
  return `${sign}${new Intl.NumberFormat(intlLocale(), { style: "percent", maximumFractionDigits: 1 }).format(Math.abs(ratio))}`;
}

const dayMonth = (iso: string, currency: string): string =>
  new Intl.DateTimeFormat(intlLocale(currency), { day: "2-digit", month: "short", timeZone: "UTC" }).format(new Date(`${iso}T00:00:00Z`));

export function AnalyticsChart({ bars, metric, series, label }: { bars: readonly Bar[]; metric: Metric; series: Series; label: string }) {
  const [ref, width] = useWidth();
  const top = niceMax(Math.max(0, ...bars.map((b) => Math.max(b.now, b.prior ?? 0))));
  const ticks = [0, top / 2, top];
  const plotW = Math.max(80, width - LEFT - 8);
  const band = plotW / Math.max(1, bars.length);
  const barW = Math.max(3, Math.min(18, band * 0.32));
  const y = (v: number) => TOP + PLOT_H - (v / top) * PLOT_H;
  const every = Math.max(1, Math.ceil(bars.length / Math.max(1, Math.floor(plotW / 64))));
  const height = TOP + PLOT_H + 28;

  return (
    <div ref={ref} className="an-chart" data-testid="analytics-chart">
      <svg width={width} height={height} viewBox={`0 0 ${width} ${height}`} role="img" aria-label={label}>
        {ticks.map((v) => (
          <g key={v}>
            <line className={v === 0 ? "chart-base" : "chart-grid"} x1={LEFT} x2={LEFT + plotW} y1={y(v)} y2={y(v)} />
            <text className="chart-tick" x={LEFT - 8} y={y(v) + 4} textAnchor="end">{metric === "total" ? axisText(Math.round(v), metric, series) : String(v)}</text>
          </g>
        ))}
        {bars.map((b, i) => {
          const center = LEFT + (i + 0.5) * band;
          return (
            <g key={b.week} data-week={b.week}>
              {b.prior !== null && <rect className="an-bar-prior" data-testid={`bar-prior-${b.week}`} x={center - barW - 1} y={y(b.prior)} width={barW} height={Math.max(0, y(0) - y(b.prior))} rx={2} />}
              <rect className="an-bar-now" data-testid={`bar-now-${b.week}`} x={center + 1} y={y(b.now)} width={barW} height={Math.max(0, y(0) - y(b.now))} rx={2} />
              {i % every === 0 && <text className="chart-tick" x={center} y={TOP + PLOT_H + 18} textAnchor="middle">{dayMonth(b.start, series.currency)}</text>}
            </g>
          );
        })}
      </svg>
    </div>
  );
}

export function AnalyticsLegend() {
  return (
    <div className="chart-legend">
      <span className="chart-key"><svg width="12" height="12" aria-hidden="true"><rect className="an-bar-now" width="12" height="12" rx="2" /></svg>{t("analytics.thisYear")}</span>
      <span className="chart-key"><svg width="12" height="12" aria-hidden="true"><rect className="an-bar-prior" x="0.75" y="0.75" width="10.5" height="10.5" rx="2" /></svg>{t("analytics.yearEarlier")}</span>
    </div>
  );
}

export function AnalyticsScreen({ api, tenantAdmin }: { api: AccountsApi; tenantAdmin: boolean }) {
  const [series, setSeries] = useState<Series>();
  const [error, setError] = useState<string>();
  const [type, setType] = useState<MovementType>("deposit");
  const [metric, setMetric] = useState<Metric>("total");

  const load = useCallback(async () => {
    setError(undefined);
    try {
      const result = await api.accounts.GET("/tenant-admin/analytics", { params: { query: {}, header: {} } });
      if (result.data) setSeries(result.data as Series);
      else setError(messageFor(result.error));
    } catch (e) {
      setError(explain(e));
    }
  }, [api]);

  useEffect(() => {
    if (tenantAdmin) void load();
  }, [tenantAdmin, load]);

  if (!tenantAdmin) {
    return (
      <>
        <PageHeader title={t("analytics.title")} />
        <Notice tone="info">{t("analytics.adminOnly")}</Notice>
      </>
    );
  }

  const header = <PageHeader title={t("analytics.title")} description={t("analytics.lede")} />;
  if (error) {
    return (
      <>
        {header}
        <Notice tone="error">{error}</Notice>
        <Button onClick={() => void load()}>{t("analytics.retry")}</Button>
      </>
    );
  }

  if (!series) {
    return (
      <>
        {header}
        <Skeleton height={320} />
      </>
    );
  }

  const bars = barsOf(series, type, metric);
  const total = movementOf(series.totals, type);
  const now = metric === "total" ? (total?.totalMinor ?? "0") : String(total?.count ?? 0);
  const priorValue = metric === "total" ? (total?.priorTotalMinor ?? null) : (total?.priorCount ?? null);
  const prior = priorValue === null ? null : String(priorValue);
  const typeName = t(TYPE_KEY[type]);
  const range = t("analytics.range", { from: series.from, to: series.to, currency: series.currency });
  const chartLabel = t("analytics.chartLabel", { type: typeName, range });
  const fresh = series.lastMovementAt
    ? t("analytics.freshness", { at: new Intl.DateTimeFormat(intlLocale(series.currency), { dateStyle: "medium", timeStyle: "short", timeZone: series.timeZone }).format(new Date(series.lastMovementAt)) })
    : t("analytics.empty");

  return (
    <>
      {header}
      <StatStrip
        label={t("analytics.summary")}
        items={[
          { label: t("analytics.inRange", { type: typeName }), value: valueText(now, metric, series) },
          { label: t("analytics.yearEarlier"), value: prior === null ? t("analytics.noComparable") : valueText(prior, metric, series) },
          { label: t("analytics.change"), value: changeText(now, prior) },
        ]}
      />
      <div className="ops-gap" />
      <Card aria-label={chartLabel}>
        <CardHeader title={typeName} description={range} />
        <CardBody>
          <div className="an-controls">
            <Segmented label={t("analytics.typeLabel")} options={MOVEMENT_TYPES.map((v) => ({ value: v, label: t(TYPE_KEY[v]) }))} value={type} onChange={setType} />
            <Segmented label={t("analytics.metricLabel")} options={[{ value: "total" as const, label: t("analytics.metric.total") }, { value: "count" as const, label: t("analytics.metric.count") }]} value={metric} onChange={setMetric} />
          </div>
          <AnalyticsLegend />
          <AnalyticsChart bars={bars} metric={metric} series={series} label={chartLabel} />
          <p className="an-note" data-testid="analytics-freshness">{fresh}</p>
          <p className="an-note" data-testid="analytics-zone">{t("analytics.zone", { zone: series.timeZone })}</p>
          <table className="an-table restack" role="table" data-testid="analytics-table">
            <caption>{chartLabel}</caption>
            <thead role="rowgroup">
              <tr role="row">
                <th scope="col" role="columnheader">{t("analytics.colWeek")}</th>
                <th scope="col" role="columnheader">{t("analytics.thisYear")}</th>
                <th scope="col" role="columnheader">{t("analytics.yearEarlier")}</th>
                <th scope="col" role="columnheader">{t("analytics.change")}</th>
              </tr>
            </thead>
            <tbody role="rowgroup">
              {bars.map((b) => (
                <tr key={b.week} role="row">
                  <th scope="row" role="rowheader" className="is-lead">{t("analytics.weekOf", { week: b.week, start: dayMonth(b.start, series.currency) })}</th>
                  <td className="num" role="cell" data-label={t("analytics.thisYear")}>{valueText(b.nowExact, metric, series)}</td>
                  <td className="num" role="cell" data-label={t("analytics.yearEarlier")}>{b.priorExact === null ? t("analytics.noComparable") : valueText(b.priorExact, metric, series)}</td>
                  <td className="num" role="cell" data-label={t("analytics.change")}>{changeText(b.nowExact, b.priorExact)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </CardBody>
      </Card>
    </>
  );
}

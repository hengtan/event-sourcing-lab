import { ArrowDown, ArrowUp } from "lucide-react";
import { t } from "../../lib/i18n";
import type { HistorySummary } from "../../lib/history";
import { fromCents } from "../../lib/money";
import { Amount } from "../../ui";
import { longDate } from "./BalanceChart";

interface Props {
  summary: HistorySummary;
  currency: string;
}

function Item({ label, note, wide, children }: { label: string; note?: string; wide?: boolean; children: React.ReactNode }) {
  return (
    <div className={wide ? "sum-item sum-wide" : "sum-item"}>
      <dt>{label}</dt>
      <dd>
        {children}
        {note && <span className="sum-note">{note}</span>}
      </dd>
    </div>
  );
}

export function ChartSummary({ summary, currency }: Props) {
  const on = (ms: number | undefined): string | undefined => (ms === undefined ? undefined : t("chart.sumOn", { date: longDate(ms) }));
  return (
    <dl className="sum" aria-label={t("chart.summary")} data-testid="chart-summary">
      <Item wide label={t("chart.sumStart")}><Amount value={fromCents(summary.startCents)} currency={currency} size="lg" /></Item>
      <Item wide label={t("chart.sumEnd")}><Amount value={fromCents(summary.endCents)} currency={currency} size="lg" /></Item>
      <Item wide label={t("chart.sumNet")}><Amount value={fromCents(summary.netCents)} currency={currency} size="lg" signed /></Item>
      <Item label={t("chart.sumLargestIn")} note={summary.largestInCents > 0 ? on(summary.largestInAt) : t("chart.sumNone")}>
        <Amount value={fromCents(summary.largestInCents)} currency={currency} size="md" signed={summary.largestInCents > 0} />
      </Item>
      <Item label={t("chart.sumLargestOut")} note={summary.largestOutCents > 0 ? on(summary.largestOutAt) : t("chart.sumNone")}>
        <Amount value={fromCents(-summary.largestOutCents) || 0} currency={currency} size="md" signed={summary.largestOutCents > 0} />
      </Item>
      <Item label={t("chart.sumCount")}><span className="num sum-count">{summary.count}</span></Item>
      <Item label={t("chart.sumAverage")}><Amount value={fromCents(summary.averageCents)} currency={currency} size="md" /></Item>
    </dl>
  );
}

export function ChartLegend() {
  return (
    <div className="chart-legend" aria-hidden="true">
      <span className="chart-key"><ArrowUp size={14} className="key-in" />{t("statement.in")}</span>
      <span className="chart-key"><ArrowDown size={14} className="key-out" />{t("statement.out")}</span>
    </div>
  );
}

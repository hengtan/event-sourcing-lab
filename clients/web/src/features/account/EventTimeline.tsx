import { useState } from "react";
import { t } from "../../lib/i18n";
import { formatMoney, localeFor } from "../../lib/money";
import { labelFor, type Line } from "./model";
import { groupByDay, passes, totals, withBalance, type Filter } from "./statement";

interface Props {
  lines: readonly Line[];
  applied?: number;
  currency?: string;
}

const filters: { value: Filter; label: () => string }[] = [
  { value: "all", label: () => t("statement.all") },
  { value: "in", label: () => t("statement.in") },
  { value: "out", label: () => t("statement.out") },
];

export function EventTimeline({ lines, applied, currency }: Props) {
  const money = (amount: number): string => formatMoney(amount, currency);
  const signed = (amount: number): string => `${amount < 0 ? "−" : "+"}${money(Math.abs(amount))}`;
  const [filter, setFilter] = useState<Filter>("all");
  if (lines.length === 0) return <p className="note">{t("statement.empty")}</p>;
  const all = withBalance(lines);
  const sum = totals(lines);
  const days = groupByDay(all.filter((e) => passes(filter, e.line)), all);
  const moved = lines.some((l) => l.amount !== 0);

  return (
    <div>
      {moved ? (
        <>
        <div className="summary" aria-label={t("statement.summary")}>
          <div className="sum in">
            <span className="sum-label">{t("statement.in")}</span>
            <span className="sum-value">{signed(sum.inflow)}</span>
          </div>
          <div className="sum out">
            <span className="sum-label">{t("statement.out")}</span>
            <span className="sum-value">{sum.outflow === 0 ? money(0) : signed(sum.outflow)}</span>
          </div>
        </div>
        <div className="seg" role="group" aria-label={t("statement.filter")}>
          {filters.map((f) => (
            <button key={f.value} type="button" aria-pressed={filter === f.value} onClick={() => setFilter(f.value)}>{f.label()}</button>
          ))}
        </div>

        </>
      ) : (
        <p className="first-run">{t("statement.firstRun")}</p>
      )}
      {days.length === 0 && <p className="note">{t("statement.noneInFilter")}</p>}
      <ol className="statement" aria-label={t("statement.events")}>
        {days.map((day) => (
          <li key={day.key} className="day">
            <div className="day-head">
              <h3>{day.label}</h3>
              <span className="day-balance">{t("statement.dayBalance", { amount: money(day.balance) })}</span>
            </div>
            <ol className="rows">
              {day.entries.map(({ line, index, balance }) => {
                const tone = line.amount < 0 ? "out" : line.amount > 0 ? "in" : "none";
                const title = line.kind === "card-purchase" && line.merchant ? line.merchant : labelFor(line.kind);
                const subtitle = line.kind === "card-purchase" && line.merchant ? labelFor(line.kind) : undefined;
                return (
                  <li key={`${line.at}-${index}`} className="row-item" data-tone={tone} data-future={applied !== undefined && index >= applied}>
                    <span className="glyph" aria-hidden="true">{tone === "in" ? "↓" : tone === "out" ? "↑" : "•"}</span>
                    <span className="what">
                      <span className="kind">{title}</span>
                      <span className="meta">{subtitle ? `${subtitle} · ` : ""}{new Date(line.at).toLocaleTimeString(localeFor(currency), { hour: "2-digit", minute: "2-digit", second: "2-digit" })}{line.reference ? ` · ${line.reference}` : ""}</span>
                    </span>
                    <span className="figures">
                      <span className="amount" data-sign={tone}>{line.amount === 0 ? "" : signed(line.amount)}</span>
                      <span className="balance">{t("statement.balance", { amount: money(balance) })}</span>
                    </span>
                  </li>
                );
              })}
            </ol>
          </li>
        ))}
      </ol>
    </div>
  );
}

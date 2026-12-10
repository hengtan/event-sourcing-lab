import { ArrowDownLeft, ArrowUpRight, Plus } from "lucide-react";
import { useState } from "react";
import { useEngineeringShown } from "../../lib/claims";
import { t } from "../../lib/i18n";
import { formatMoney, localeFor } from "../../lib/money";
import { Card, EmptyState, Notice, Segmented } from "../../ui";
import { labelFor, type Line } from "./model";
import { groupByDay, passes, totals, withBalance, type Filter } from "./statement";

interface Props {
  lines: readonly Line[];
  applied?: number;
  currency?: string;
}

const filters = (): { value: Filter; label: string }[] => [
  { value: "all", label: t("statement.all") },
  { value: "in", label: t("statement.in") },
  { value: "out", label: t("statement.out") },
];

function Glyph({ tone, kind }: { tone: string; kind: string }) {
  if (tone === "in") return <ArrowDownLeft size={16} aria-hidden="true" />;
  if (tone === "out") return <ArrowUpRight size={16} aria-hidden="true" />;
  return kind === "account-opened" ? <Plus size={16} aria-hidden="true" /> : <span className="glyph-dot" />;
}

export function EventTimeline({ lines, applied, currency }: Props) {
  const engineering = useEngineeringShown();
  const money = (amount: number): string => formatMoney(amount, currency);
  const signed = (amount: number): string => `${amount < 0 ? "−" : "+"}${money(Math.abs(amount))}`;
  const [filter, setFilter] = useState<Filter>("all");
  if (lines.length === 0) return <EmptyState title={t("statement.empty")} />;
  const all = withBalance(lines);
  const sum = totals(lines);
  const days = groupByDay(all.filter((e) => passes(filter, e.line)), all);
  const moved = lines.some((l) => l.amount !== 0);

  return (
    <div className="timeline">
      {moved ? (
        <div className="tx-toolbar">
          <Segmented label={t("statement.filter")} options={filters()} value={filter} onChange={setFilter} />
          <dl className="tx-summary" aria-label={t("statement.summary")}>
            <div className="tx-sum" data-tone="in">
              <dt>{t("statement.in")}</dt>
              <dd className="num">{signed(sum.inflow)}</dd>
            </div>
            <div className="tx-sum" data-tone="out">
              <dt>{t("statement.out")}</dt>
              <dd className="num">{sum.outflow === 0 ? money(0) : signed(sum.outflow)}</dd>
            </div>
          </dl>
        </div>
      ) : (
        <Notice tone="info">{t("statement.firstRun")}</Notice>
      )}
      {days.length === 0 && <Notice tone="info">{t("statement.noneInFilter")}</Notice>}
      <Card flush as="div" className={days.length === 0 ? "is-hidden" : undefined}>
        <ol className="statement" aria-label={t("statement.events")}>
          {days.map((day) => (
            <li key={day.key} className="day">
              <div className="day-head">
                <h3>{day.label}</h3>
                <span className="day-balance num">{t("statement.dayBalance", { amount: money(day.balance) })}</span>
              </div>
              <ol className="rows">
                {day.entries.map(({ line, index, balance }) => {
                  const tone = line.amount < 0 ? "out" : line.amount > 0 ? "in" : "none";
                  const title = line.kind === "card-purchase" && line.merchant ? line.merchant : labelFor(line.kind);
                  const subtitle = line.kind === "card-purchase" && line.merchant ? labelFor(line.kind) : undefined;
                  return (
                    <li key={`${line.at}-${index}`} className="row-item" data-tone={tone} data-future={applied !== undefined && index >= applied}>
                      <span className="glyph"><Glyph tone={tone} kind={line.kind} /></span>
                      <span className="what">
                        <span className="kind">{title}</span>
                        <span className="meta">{subtitle ? `${subtitle} · ` : ""}{new Date(line.at).toLocaleTimeString(localeFor(currency), { hour: "2-digit", minute: "2-digit", second: "2-digit" })}{engineering && line.reference ? ` · ${line.reference}` : ""}</span>
                      </span>
                      <span className="figures">
                        <span className="amount" data-sign={tone}>{line.amount === 0 ? "" : signed(line.amount)}</span>
                        <span className="balance num">{t("statement.balance", { amount: money(balance) })}</span>
                      </span>
                    </li>
                  );
                })}
              </ol>
            </li>
          ))}
        </ol>
      </Card>
    </div>
  );
}

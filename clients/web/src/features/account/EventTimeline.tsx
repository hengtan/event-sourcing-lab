import { ArrowDownLeft, ArrowUpRight, ChevronDown, ChevronUp, EyeOff } from "lucide-react";
import { useState } from "react";
import { useEngineeringShown } from "../../lib/claims";
import { t } from "../../lib/i18n";
import { localeFor } from "../../lib/money";
import { Amount, EmptyState, Labeled, Money, Notice, Segmented } from "../../ui";
import { describeLine } from "./describe";
import type { Line } from "./model";
import { groupByDay, passes, totals, withBalance, type Filter } from "./statement";

interface Props {
  lines: readonly Line[];
  applied?: number;
  currency?: string;
  filter?: Filter;
  onFilterChange?: (filter: Filter) => void;
  toolbar?: boolean;
  onOpen?: (index: number) => void;
  openIndex?: number;
}

export const filterOptions = (): { value: Filter; label: string }[] => [
  { value: "all", label: t("statement.all") },
  { value: "in", label: t("statement.in") },
  { value: "out", label: t("statement.out") },
];

function Glyph({ tone, line }: { tone: string; line: Line }) {
  const view = describeLine(line);
  const Icon = view.icon;
  if (Icon) return <Icon size={16} aria-hidden="true" />;
  if (tone === "in") return <ArrowDownLeft size={16} aria-hidden="true" />;
  if (tone === "out") return <ArrowUpRight size={16} aria-hidden="true" />;
  return <span className="glyph-dot" />;
}

export function EventTimeline({ lines, applied, currency, filter: controlled, onFilterChange, toolbar = true, onOpen, openIndex }: Props) {
  const engineering = useEngineeringShown();
  const [inner, setInner] = useState<Filter>("all");
  const [showFuture, setShowFuture] = useState(false);
  const filter = controlled ?? inner;
  const setFilter = onFilterChange ?? setInner;
  if (lines.length === 0) return <EmptyState title={t("statement.empty")} />;
  const all = withBalance(lines);
  const sum = totals(lines);
  const hidden = applied === undefined ? 0 : lines.length - applied;
  const visible = all.filter((e) => passes(filter, e.line) && (showFuture || applied === undefined || e.index < applied));
  const days = groupByDay(visible, all);
  const moved = lines.some((l) => l.amount !== 0);

  return (
    <div className="timeline">
      {toolbar && moved && (
        <div className="tx-toolbar">
          <Segmented label={t("statement.filter")} options={filterOptions()} value={filter} onChange={setFilter} />
          <dl className="tx-summary" aria-label={t("statement.summary")}>
            <div className="tx-sum" data-tone="in">
              <dt>{t("statement.in")}</dt>
              <dd className="num"><Money value={sum.inflow} currency={currency} signed /></dd>
            </div>
            <div className="tx-sum" data-tone="out">
              <dt>{t("statement.out")}</dt>
              <dd className="num"><Money value={sum.outflow} currency={currency} signed={sum.outflow !== 0} /></dd>
            </div>
          </dl>
        </div>
      )}
      {!moved && <Notice tone="info">{t("statement.firstRun")}</Notice>}
      {hidden > 0 && (
        <div className="collapsed">
          <EyeOff size={16} aria-hidden="true" />
          <span>{t(hidden === 1 ? "travel.hiddenOne" : "travel.hiddenMany", { count: hidden })}</span>
          <button type="button" className="btn btn-link collapsed-toggle" aria-expanded={showFuture} onClick={() => setShowFuture((v) => !v)}>
            {showFuture ? t("travel.hide") : t("travel.show")}
            {showFuture ? <ChevronUp size={14} aria-hidden="true" /> : <ChevronDown size={14} aria-hidden="true" />}
          </button>
        </div>
      )}
      {days.length === 0 && moved && <Notice tone="info">{t("statement.noneInFilter")}</Notice>}
      <ol className={days.length === 0 ? "statement is-hidden" : "statement"} aria-label={t("statement.events")}>
        {days.map((day) => (
          <li key={day.key} className="day">
            <div className="day-head">
              <h3>{day.label}</h3>
              <span className="day-balance num"><Labeled template={(slot) => t("statement.dayBalance", { amount: slot })}><Money value={day.balance} currency={currency} /></Labeled></span>
            </div>
            <ol className="rows">
              {day.entries.map(({ line, index, balance }) => {
                const tone = line.amount < 0 ? "out" : line.amount > 0 ? "in" : "none";
                const view = describeLine(line);
                const future = applied !== undefined && index >= applied;
                const body = (
                  <>
                    <span className="glyph"><Glyph tone={tone} line={line} /></span>
                    <span className="what">
                      <span className="kind">{view.title}</span>
                      <span className="meta">{view.subtitle ? `${view.subtitle} · ` : ""}{new Date(line.at).toLocaleTimeString(localeFor(currency), { hour: "2-digit", minute: "2-digit", second: "2-digit" })}{engineering && line.reference ? ` · ${line.reference}` : ""}</span>
                    </span>
                    <span className="figures">
                      <span className="amount">{line.amount === 0 ? "" : <Amount value={line.amount} currency={currency} size="md" signed />}</span>
                      <span className="balance num"><Labeled template={(slot) => t("statement.balance", { amount: slot })}><Money value={balance} currency={currency} /></Labeled></span>
                    </span>
                  </>
                );
                return (
                  <li key={line.id} className="row-item" data-tone={tone} data-future={future} data-selected={openIndex === index ? "true" : undefined}>
                    {onOpen ? (
                      <button type="button" className="tx" aria-haspopup="dialog" onClick={() => onOpen(index)}>{body}</button>
                    ) : (
                      <div className="tx">{body}</div>
                    )}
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

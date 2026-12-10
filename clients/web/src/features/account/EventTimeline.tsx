import { useState } from "react";
import { formatMoney } from "../../lib/money";
import { labelFor, type Line } from "./model";
import { groupByDay, passes, totals, withBalance, type Filter } from "./statement";

interface Props {
  lines: readonly Line[];
  applied?: number;
}

const filters: { value: Filter; label: string }[] = [
  { value: "all", label: "Tudo" },
  { value: "in", label: "Entradas" },
  { value: "out", label: "Saídas" },
];

const signed = (amount: number): string => `${amount < 0 ? "−" : "+"}${formatMoney(Math.abs(amount))}`;

export function EventTimeline({ lines, applied }: Props) {
  const [filter, setFilter] = useState<Filter>("all");
  if (lines.length === 0) return <p className="note">Nenhum evento ainda.</p>;
  const all = withBalance(lines);
  const sum = totals(lines);
  const days = groupByDay(all.filter((e) => passes(filter, e.line)), all);

  return (
    <div>
      <div className="summary" aria-label="Resumo do extrato">
        <div className="sum in">
          <span className="sum-label">Entradas</span>
          <span className="sum-value">{signed(sum.inflow)}</span>
        </div>
        <div className="sum out">
          <span className="sum-label">Saídas</span>
          <span className="sum-value">{sum.outflow === 0 ? formatMoney(0) : signed(sum.outflow)}</span>
        </div>
      </div>
      <div className="seg" role="group" aria-label="Filtrar extrato">
        {filters.map((f) => (
          <button key={f.value} type="button" aria-pressed={filter === f.value} onClick={() => setFilter(f.value)}>{f.label}</button>
        ))}
      </div>
      {days.length === 0 && <p className="note">Nenhuma movimentação neste filtro.</p>}
      <ol className="statement" aria-label="Eventos da conta">
        {days.map((day) => (
          <li key={day.key} className="day">
            <div className="day-head">
              <h3>{day.label}</h3>
              <span className="day-balance">Saldo do dia {formatMoney(day.balance)}</span>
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
                      <span className="meta">{subtitle ? `${subtitle} · ` : ""}{new Date(line.at).toLocaleTimeString("pt-BR", { hour: "2-digit", minute: "2-digit", second: "2-digit" })}{line.reference ? ` · ${line.reference}` : ""}</span>
                    </span>
                    <span className="figures">
                      <span className="amount" data-sign={tone}>{line.amount === 0 ? "" : signed(line.amount)}</span>
                      <span className="balance">Saldo {formatMoney(balance)}</span>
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

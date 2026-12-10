import { formatMoney } from "../../lib/money";
import { labelFor, type Line } from "./model";

interface Props {
  lines: readonly Line[];
  applied?: number;
}

export function EventTimeline({ lines, applied }: Props) {
  if (lines.length === 0) return <p className="note">Nenhum evento ainda.</p>;
  return (
    <ol className="timeline" aria-label="Eventos da conta">
      {lines.map((line, i) => (
        <li key={`${line.at}-${i}`} data-future={applied !== undefined && i >= applied}>
          <span className="kind">{labelFor(line.kind)}{line.merchant ? <span className="merchant"> · {line.merchant}</span> : null}</span>
          <span className="amount" data-sign={line.amount < 0 ? "out" : "in"}>
            {line.amount === 0 ? "" : `${line.amount < 0 ? "−" : "+"}${formatMoney(Math.abs(line.amount))}`}
          </span>
          <span className="meta">{new Date(line.at).toLocaleString("pt-BR")}{line.reference ? ` · ${line.reference}` : ""}</span>
        </li>
      ))}
    </ol>
  );
}

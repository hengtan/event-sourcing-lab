import { formatMoney } from "../../lib/money";
import type { OrderSnapshot } from "./model";

interface Reaction {
  service: string;
  text: string;
  tone: "ok" | "warn" | "idle";
}

function reactionsOf({ order, reactions }: OrderSnapshot): Reaction[] {
  const cancelled = order.status === "Cancelled";
  const final = cancelled || order.status === "Completed";
  const { payment, flag, invoice, notifications } = reactions;
  return [
    {
      service: "Pagamentos",
      text: payment ? `${payment.status === "Approved" ? "Aprovado" : "Recusado"}, ${formatMoney(payment.amount)}` : cancelled ? "Nada foi cobrado" : "Aguardando",
      tone: payment ? (payment.status === "Approved" ? "ok" : "warn") : cancelled ? "warn" : "idle",
    },
    {
      service: "Antifraude",
      text: flag ? "Pedido sinalizado" : final ? "Sem alerta registrado" : "Analisando",
      tone: flag ? "warn" : final ? "ok" : "idle",
    },
    {
      service: "Notas fiscais",
      text: invoice ? `${invoice.number}, ${formatMoney(invoice.amount)}` : cancelled ? "Não se aplica" : "Aguardando",
      tone: invoice ? "ok" : cancelled ? "idle" : "idle",
    },
    {
      service: "Notificações",
      text: notifications.length > 0 ? `${notifications.length} ${notifications.length === 1 ? "mensagem enviada" : "mensagens enviadas"}` : "Aguardando",
      tone: notifications.length > 0 ? "ok" : "idle",
    },
  ];
}

export function Reactions({ snapshot }: { snapshot: OrderSnapshot }) {
  return (
    <ul className="list reactions" aria-label="Quem já reagiu">
      {reactionsOf(snapshot).map((r) => (
        <li key={r.service} data-tone={r.tone}>
          <span>{r.service}</span>
          <span className={`chip ${r.tone === "idle" ? "" : r.tone}`}>
            <span className="dot" aria-hidden="true" />
            {r.text}
          </span>
        </li>
      ))}
    </ul>
  );
}

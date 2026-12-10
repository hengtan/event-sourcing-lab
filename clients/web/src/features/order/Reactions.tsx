import { Check, Clock, TriangleAlert } from "lucide-react";
import { t } from "../../lib/i18n";
import { Badge } from "../../ui";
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
      service: t("reaction.payments"),
      text: payment ? t(payment.status === "Approved" ? "reaction.approved" : "reaction.declined", { amount: formatMoney(payment.amount) }) : cancelled ? t("reaction.notCharged") : t("reaction.waiting"),
      tone: payment ? (payment.status === "Approved" ? "ok" : "warn") : cancelled ? "warn" : "idle",
    },
    {
      service: t("reaction.fraud"),
      text: flag ? t("reaction.flagged") : final ? t("reaction.noAlert") : t("reaction.analysing"),
      tone: flag ? "warn" : final ? "ok" : "idle",
    },
    {
      service: t("reaction.invoices"),
      text: invoice ? t("reaction.invoice", { number: invoice.number, amount: formatMoney(invoice.amount) }) : cancelled ? t("reaction.notApplicable") : t("reaction.waiting"),
      tone: invoice ? "ok" : cancelled ? "idle" : "idle",
    },
    {
      service: t("reaction.notifications"),
      text: notifications.length > 0 ? t(notifications.length === 1 ? "reaction.sentOne" : "reaction.sentMany", { count: notifications.length }) : t("reaction.waiting"),
      tone: notifications.length > 0 ? "ok" : "idle",
    },
  ];
}

const iconOf = { ok: Check, warn: TriangleAlert, idle: Clock } as const;

export function Reactions({ snapshot }: { snapshot: OrderSnapshot }) {
  return (
    <ul className="react-list" aria-label={t("order.reactedTitle")}>
      {reactionsOf(snapshot).map((r) => (
        <li key={r.service} data-tone={r.tone}>
          <span className="react-service">{r.service}</span>
          <Badge tone={r.tone === "idle" ? "neutral" : r.tone} icon={iconOf[r.tone]}>{r.text}</Badge>
        </li>
      ))}
    </ul>
  );
}

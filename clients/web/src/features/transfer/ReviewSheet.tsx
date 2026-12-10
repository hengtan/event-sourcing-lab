import { Check, ShieldCheck, Wallet } from "lucide-react";
import { t } from "../../lib/i18n";
import { Amount, Button, Notice, Sheet, Stepper, type StepperItem } from "../../ui";
import { maskOf } from "../account/useAccounts";

export interface Side {
  id: string;
  balanceAfter?: number;
}

interface Props {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  amount: number;
  currency?: string;
  from: Side;
  to: Side;
  busy: boolean;
  error?: string;
  onConfirm: () => void;
}

function Leg({ label, side, currency }: { label: string; side: Side; currency?: string }) {
  return (
    <li className="rt">
      <span className="glyph"><Wallet size={16} aria-hidden="true" /></span>
      <span className="rt-t">
        <span className="rt-label">{label}</span>
        <span className="rt-name">{t("picker.current")} {maskOf(side.id)}</span>
      </span>
      {side.balanceAfter !== undefined && (
        <span className="rt-r">
          <span className="rt-label">{t("transfer.balanceAfter")}</span>
          <Amount value={side.balanceAfter} currency={currency} size="md" />
        </span>
      )}
    </li>
  );
}

export function ReviewSheet({ open, onOpenChange, amount, currency, from, to, busy, error, onConfirm }: Props) {
  const steps: StepperItem[] = [
    { key: "debit-source", label: t("transfer.step.debit-source"), state: "waiting", status: maskOf(from.id) },
    { key: "credit-destination", label: t("transfer.step.credit-destination"), state: "waiting", status: maskOf(to.id) },
    { key: "notify-participants", label: t("transfer.step.notify-participants"), state: "waiting", status: t("transfer.receiptWord") },
  ];
  return (
    <Sheet
      open={open}
      onOpenChange={onOpenChange}
      title={t("transfer.reviewTitle")}
      subtitle={t("transfer.reviewLede")}
      variant="side"
      footer={
        <>
          <Button variant="secondary" size="lg" onClick={() => onOpenChange(false)} disabled={busy}>{t("common.back")}</Button>
          <Button variant="primary" size="lg" loading={busy} onClick={onConfirm}>{busy ? t("common.sending") : t("transfer.confirm")}</Button>
        </>
      }
    >
      <div className="review-amount">
        <span className="review-label">{t("transfer.youSend")}</span>
        <Amount value={amount} currency={currency} size="display" testId="review-amount" />
      </div>
      <ul className="route" aria-label={t("transfer.route")}>
        <Leg label={t("transfer.from")} side={from} currency={currency} />
        <Leg label={t("transfer.to")} side={to} currency={currency} />
      </ul>
      <dl className="kv">
        <div className="kv-row"><dt>{t("transfer.fee")}</dt><dd className="ok-t"><Check size={16} aria-hidden="true" />{t("transfer.noFee")}</dd></div>
        <div className="kv-row"><dt>{t("transfer.arrival")}</dt><dd>{t("transfer.instant")}</dd></div>
      </dl>
      <div className="review-steps">
        <h3 className="review-label">{t("transfer.whatHappens")}</h3>
        <Stepper items={steps} label={t("transfer.whatHappens")} />
      </div>
      <p className="note">
        <ShieldCheck size={16} aria-hidden="true" />
        <span><strong>{t("transfer.idemTitle")}</strong> {t("transfer.idemText")}</span>
      </p>
      {error && <Notice tone="error">{error}</Notice>}
    </Sheet>
  );
}

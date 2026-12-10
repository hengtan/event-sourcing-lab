import { useState, type FormEvent } from "react";
import { t } from "../../lib/i18n";
import { currencySymbol, parseAmount } from "../../lib/money";
import { Button, Input, MoneyInput, Notice, Segmented, notify } from "../../ui";
import type { CommandInput } from "./useAccount";
import type { Intent } from "./model";

const options = (): { value: Intent; label: string }[] => [
  { value: "deposit", label: t("command.deposit") },
  { value: "withdraw", label: t("command.withdraw") },
  { value: "card", label: t("command.card") },
];

interface Props {
  busy: boolean;
  currency: string;
  onSubmit: (input: CommandInput) => Promise<boolean>;
}

export function CommandForm({ busy, currency, onSubmit }: Props) {
  const [intent, setIntent] = useState<Intent>("deposit");
  const [amount, setAmount] = useState("");
  const [merchant, setMerchant] = useState("");
  const [invalid, setInvalid] = useState(false);

  async function submit(event: FormEvent) {
    event.preventDefault();
    const value = parseAmount(amount);
    if (value === undefined || (intent === "card" && merchant.trim() === "")) {
      setInvalid(true);
      return;
    }
    setInvalid(false);
    const done = await onSubmit({ intent, amount: value, merchant: merchant.trim() });
    if (done) {
      setAmount("");
      notify(t("command.done"));
    }
  }

  return (
    <form onSubmit={submit} noValidate className="op-form">
      <Segmented fill label={t("command.kind")} options={options()} value={intent} onChange={setIntent} />
      <MoneyInput label={t("command.amountLabel")} currency={currencySymbol(currency)} placeholder={t("command.amountPlaceholder")} value={amount} onChange={(e) => setAmount(e.target.value)} />
      {intent === "card" && <Input label={t("command.merchant")} value={merchant} onChange={(e) => setMerchant(e.target.value)} />}
      <Button variant="primary" size="lg" block type="submit" loading={busy}>{busy ? t("common.sending") : t("common.confirm")}</Button>
      {invalid && <Notice tone="error">{intent === "card" ? t("command.invalidCard") : t("command.invalid")}</Notice>}
    </form>
  );
}

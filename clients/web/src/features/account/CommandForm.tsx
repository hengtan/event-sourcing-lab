import { useState, type FormEvent } from "react";
import { parseAmount } from "../../lib/money";
import type { CommandInput } from "./useAccount";
import type { Intent } from "./model";

const options: { intent: Intent; label: string }[] = [
  { intent: "deposit", label: "Depositar" },
  { intent: "withdraw", label: "Sacar" },
  { intent: "card", label: "Cartão" },
];

interface Props {
  busy: boolean;
  onSubmit: (input: CommandInput) => Promise<boolean>;
}

export function CommandForm({ busy, onSubmit }: Props) {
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
    if (done) setAmount("");
  }

  return (
    <form onSubmit={submit} noValidate>
      <div className="seg" role="group" aria-label="Tipo de operação">
        {options.map((o) => (
          <button key={o.intent} type="button" aria-pressed={intent === o.intent} onClick={() => setIntent(o.intent)}>
            {o.label}
          </button>
        ))}
      </div>
      <div className="stack">
        <input className="field" inputMode="decimal" placeholder="Valor, ex. 150,00" aria-label="Valor" value={amount} onChange={(e) => setAmount(e.target.value)} />
        {intent === "card" && (
          <input className="field" placeholder="Estabelecimento" aria-label="Estabelecimento" value={merchant} onChange={(e) => setMerchant(e.target.value)} />
        )}
        <button className="pill wide" type="submit" disabled={busy}>
          {busy ? "Enviando" : "Confirmar"}
        </button>
      </div>
      {invalid && <p className="error" role="alert">{intent === "card" ? "Informe um valor maior que zero e o estabelecimento." : "Informe um valor maior que zero."}</p>}
    </form>
  );
}

import { useCallback, useState, type FormEvent } from "react";
import type { TransfersApi } from "../../lib/lab";
import { isAccountId, parseAmount } from "../../lib/money";
import type { KnownAccount } from "../../lib/storage";
import { useStart } from "../../lib/useStart";

interface Input {
  fromAccountId: string;
  toAccountId: string;
  amount: number;
}

interface Props {
  api: TransfersApi;
  known: readonly KnownAccount[];
  onStarted: (transferId: string) => void;
}

export function TransferForm({ api, known, onStarted }: Props) {
  const [from, setFrom] = useState(known[0]?.id ?? "");
  const [to, setTo] = useState(known[1]?.id ?? "");
  const [value, setValue] = useState("");
  const [problem, setProblem] = useState<string>();

  const send = useCallback(
    (input: Input, key: string) => api.transfers.POST("/transfers", { params: { header: { "Idempotency-Key": key } }, body: input }),
    [api],
  );
  const { start, busy, error } = useStart(send);

  async function submit(event: FormEvent) {
    event.preventDefault();
    const source = from.trim().toLowerCase();
    const target = to.trim().toLowerCase();
    const amount = parseAmount(value);
    if (!isAccountId(source) || !isAccountId(target)) return setProblem("Informe os dois identificadores de conta.");
    if (source === target) return setProblem("Origem e destino precisam ser contas diferentes.");
    if (amount === undefined) return setProblem("Informe um valor maior que zero.");
    setProblem(undefined);
    const started = await start({ fromAccountId: source, toAccountId: target, amount });
    if (started) onStarted(started.transferId);
  }

  return (
    <>
      <p className="eyebrow">Transferência</p>
      <h1>Mover dinheiro entre contas</h1>
      <p className="lede">Uma saga orquestrada. Cada etapa é um passo; se uma falha, o que já foi feito é desfeito.</p>
      <section className="card" aria-label="Nova transferência">
        <form onSubmit={submit} noValidate>
          <div className="stack">
            <label className="stack">
              <span className="fl">De</span>
              <input className="field" list="known-accounts" aria-label="Conta de origem" placeholder="Conta de origem" value={from} onChange={(e) => setFrom(e.target.value)} />
            </label>
            <label className="stack">
              <span className="fl">Para</span>
              <input className="field" list="known-accounts" aria-label="Conta de destino" placeholder="Conta de destino" value={to} onChange={(e) => setTo(e.target.value)} />
            </label>
            <datalist id="known-accounts">{known.map((a) => <option key={a.id} value={a.id} />)}</datalist>
            <label className="stack">
              <span className="fl">Valor</span>
              <input className="field" inputMode="decimal" aria-label="Valor" placeholder="Valor, por exemplo 50,00" value={value} onChange={(e) => setValue(e.target.value)} />
            </label>
          </div>
          <div className="row" style={{ marginTop: 16 }}>
            <button className="pill wide" type="submit" disabled={busy}>{busy ? "Enviando" : "Transferir"}</button>
          </div>
        </form>
        {(problem ?? error) && <p className="error" role="alert">{problem ?? error}</p>}
      </section>
    </>
  );
}

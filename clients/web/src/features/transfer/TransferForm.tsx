import { useCallback, useState, type FormEvent } from "react";
import type { TransfersApi } from "../../lib/lab";
import { t } from "../../lib/i18n";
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
    if (!isAccountId(source) || !isAccountId(target)) return setProblem(t("transfer.needBoth"));
    if (source === target) return setProblem(t("transfer.same"));
    if (amount === undefined) return setProblem(t("transfer.needAmount"));
    setProblem(undefined);
    const started = await start({ fromAccountId: source, toAccountId: target, amount });
    if (started) onStarted(started.transferId);
  }

  return (
    <>
      <p className="eyebrow">{t("transfer.eyebrow")}</p>
      <h1>{t("transfer.formTitle")}</h1>
      <p className="lede">{t("transfer.formLede")}</p>
      <section className="card" aria-label={t("transfer.formLabel")}>
        <form onSubmit={submit} noValidate>
          <div className="stack">
            <label className="stack">
              <span className="fl">{t("transfer.from")}</span>
              <input className="field" list="known-accounts" aria-label={t("transfer.fromLabel")} placeholder={t("transfer.fromLabel")} value={from} onChange={(e) => setFrom(e.target.value)} />
            </label>
            <label className="stack">
              <span className="fl">{t("transfer.to")}</span>
              <input className="field" list="known-accounts" aria-label={t("transfer.toLabel")} placeholder={t("transfer.toLabel")} value={to} onChange={(e) => setTo(e.target.value)} />
            </label>
            <datalist id="known-accounts">{known.map((a) => <option key={a.id} value={a.id} />)}</datalist>
            <label className="stack">
              <span className="fl">{t("transfer.amount")}</span>
              <input className="field" inputMode="decimal" aria-label={t("transfer.amount")} placeholder={t("transfer.amountPlaceholder")} value={value} onChange={(e) => setValue(e.target.value)} />
            </label>
          </div>
          <div className="row" style={{ marginTop: 16 }}>
            <button className="pill wide" type="submit" disabled={busy}>{busy ? t("common.sending") : t("transfer.submit")}</button>
          </div>
        </form>
        {(problem ?? error) && <p className="error" role="alert">{problem ?? error}</p>}
      </section>
    </>
  );
}

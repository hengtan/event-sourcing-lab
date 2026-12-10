import { useState } from "react";
import { explain, messageFor } from "../../lib/errors";
import type { OrdersApi } from "../../lib/lab";
import { formatMoney, isAccountId } from "../../lib/money";
import { customerId, lastOrder } from "../../lib/storage";
import { headline, type OrderSnapshot } from "../order/model";
import { readOrder } from "../order/useOrder";

export const erased = "[erased]";

export function PrivacyScreen({ api }: { api: OrdersApi }) {
  const [customer, setCustomer] = useState(() => customerId());
  const [order, setOrder] = useState(() => lastOrder());
  const [snapshot, setSnapshot] = useState<OrderSnapshot>();
  const [confirming, setConfirming] = useState(false);
  const [done, setDone] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();

  async function look(): Promise<boolean> {
    const id = order.trim().toLowerCase();
    if (!isAccountId(id)) {
      setError("Informe o identificador de um pedido.");
      return false;
    }
    try {
      setSnapshot(await readOrder(api, id));
      return true;
    } catch (e) {
      setError(explain(e));
      return false;
    }
  }

  async function consult() {
    setBusy(true);
    setError(undefined);
    await look();
    setBusy(false);
  }

  async function erase() {
    const id = customer.trim().toLowerCase();
    if (!isAccountId(id)) return setError("Informe o identificador do cliente.");
    setBusy(true);
    setError(undefined);
    try {
      const result = await api.orders.DELETE("/customers/{customerId}/personal-data", { params: { path: { customerId: id }, header: {} } });
      if (!result.response.ok) {
        setError(messageFor(result.error));
        return;
      }
      setDone(true);
      setConfirming(false);
      if (isAccountId(order.trim())) await look();
    } catch (e) {
      setError(explain(e));
    } finally {
      setBusy(false);
    }
  }

  return (
    <>
      <p className="eyebrow">Privacidade</p>
      <h1>O dado sumiu e o pedido ficou?</h1>
      <p className="lede">Apagar os dados pessoais descarta a chave que os protege. O e-mail deixa de ser legível, e o pedido, o pagamento e a nota continuam no histórico.</p>

      <section className="card" aria-label="Apagar dados pessoais">
        <div className="stack">
          <label className="stack">
            <span className="fl">Identificador do cliente</span>
            <input className="field" aria-label="Identificador do cliente" placeholder="Identificador do cliente" value={customer} onChange={(e) => setCustomer(e.target.value)} />
          </label>
          <label className="stack">
            <span className="fl">Identificador do pedido</span>
            <input className="field" aria-label="Identificador do pedido" placeholder="Pedido para conferir" value={order} onChange={(e) => setOrder(e.target.value)} />
          </label>
        </div>
        <div className="row" style={{ marginTop: 16 }}>
          <button className="ghost" type="button" onClick={() => void consult()} disabled={busy}>Consultar pedido</button>
          {!confirming && !done && <button className="pill danger" type="button" onClick={() => setConfirming(true)} disabled={busy}>Apagar dados pessoais</button>}
        </div>
        {confirming && (
          <div className="confirm" role="group" aria-label="Confirmação">
            <p>Isto não pode ser desfeito. A chave do cliente será descartada e o e-mail ficará ilegível para sempre.</p>
            <div className="row">
              <button className="pill danger" type="button" onClick={() => void erase()} disabled={busy}>Sim, apagar</button>
              <button className="ghost" type="button" onClick={() => setConfirming(false)} disabled={busy}>Cancelar</button>
            </div>
          </div>
        )}
        {done && <p className="note" role="status">Dados pessoais apagados.</p>}
        {error && <p className="error" role="alert">{error}</p>}
      </section>

      {snapshot && (
        <section className="card" aria-label="Pedido depois">
          <h2>{headline(snapshot.order.status)}</h2>
          <p className="note" style={{ marginTop: 0 }}>Total {formatMoney(snapshot.order.total)}</p>
          <ul className="list" aria-label="Mensagens enviadas">
            {snapshot.reactions.notifications.map((n, i) => (
              <li key={`${n.kind}-${i}`}>
                <span>{n.recipient === erased ? "Dado apagado" : (n.recipient ?? "Sem destinatário")}</span>
                <span className="note" style={{ margin: 0 }}>{n.kind}</span>
              </li>
            ))}
            {snapshot.reactions.notifications.length === 0 && <li><span className="note" style={{ margin: 0 }}>Nenhuma mensagem registrada.</span></li>}
          </ul>
        </section>
      )}
    </>
  );
}

import { useState } from "react";
import { explain, messageFor } from "../../lib/errors";
import { t } from "../../lib/i18n";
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
      setError(t("privacy.needOrder"));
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
    if (!isAccountId(id)) return setError(t("privacy.needCustomer"));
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
      <p className="eyebrow">{t("privacy.eyebrow")}</p>
      <h1>{t("privacy.title")}</h1>
      <p className="lede">{t("privacy.lede")}</p>

      <section className="card" aria-label={t("privacy.cardLabel")}>
        <div className="stack">
          <label className="stack">
            <span className="fl">{t("privacy.customerId")}</span>
            <input className="field" aria-label={t("privacy.customerId")} placeholder={t("privacy.customerId")} value={customer} onChange={(e) => setCustomer(e.target.value)} />
          </label>
          <label className="stack">
            <span className="fl">{t("privacy.orderId")}</span>
            <input className="field" aria-label={t("privacy.orderId")} placeholder={t("privacy.orderPlaceholder")} value={order} onChange={(e) => setOrder(e.target.value)} />
          </label>
        </div>
        <div className="row" style={{ marginTop: 16 }}>
          <button className="ghost" type="button" onClick={() => void consult()} disabled={busy}>{t("privacy.consult")}</button>
          {!confirming && !done && <button className="pill danger" type="button" onClick={() => setConfirming(true)} disabled={busy}>{t("privacy.erase")}</button>}
        </div>
        {confirming && (
          <div className="confirm" role="group" aria-label={t("privacy.confirmGroup")}>
            <p>{t("privacy.confirmText")}</p>
            <div className="row">
              <button className="pill danger" type="button" onClick={() => void erase()} disabled={busy}>{t("privacy.yes")}</button>
              <button className="ghost" type="button" onClick={() => setConfirming(false)} disabled={busy}>{t("common.cancel")}</button>
            </div>
          </div>
        )}
        {done && <p className="note" role="status">{t("privacy.done")}</p>}
        {error && <p className="error" role="alert">{error}</p>}
      </section>

      {snapshot && (
        <section className="card" aria-label={t("privacy.after")}>
          <h2>{headline(snapshot.order.status)}</h2>
          <p className="note" style={{ marginTop: 0 }}>{t("privacy.total", { amount: formatMoney(snapshot.order.total) })}</p>
          <ul className="list" aria-label={t("privacy.messages")}>
            {snapshot.reactions.notifications.map((n, i) => (
              <li key={`${n.kind}-${i}`}>
                <span>{n.recipient === erased ? t("privacy.erasedValue") : (n.recipient ?? t("privacy.noRecipient"))}</span>
                <span className="note" style={{ margin: 0 }}>{n.kind}</span>
              </li>
            ))}
            {snapshot.reactions.notifications.length === 0 && <li><span className="note" style={{ margin: 0 }}>{t("privacy.noMessages")}</span></li>}
          </ul>
        </section>
      )}
    </>
  );
}

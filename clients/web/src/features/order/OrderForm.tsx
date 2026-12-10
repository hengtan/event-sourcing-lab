import { useCallback, useState, type FormEvent } from "react";
import { explain } from "../../lib/errors";
import type { OrdersApi } from "../../lib/lab";
import { t } from "../../lib/i18n";
import { parseAmount } from "../../lib/money";
import { customerId } from "../../lib/storage";
import { useStart } from "../../lib/useStart";

interface Input {
  customerId: string;
  customerEmail: string;
  lines: { sku: string; quantity: number; unitPrice: number }[];
}

interface Props {
  api: OrdersApi;
  onStarted: (orderId: string) => void;
}

export function OrderForm({ api, onStarted }: Props) {
  const [email, setEmail] = useState("cliente@example.com");
  const [sku, setSku] = useState("SKU-DEMO");
  const [quantity, setQuantity] = useState("1");
  const [price, setPrice] = useState("49,90");
  const [problem, setProblem] = useState<string>();
  const [stock, setStock] = useState<string>();

  const send = useCallback((input: Input, key: string) => api.orders.POST("/orders", { params: { header: { "Idempotency-Key": key } }, body: input }), [api]);
  const { start, busy, error } = useStart(send);

  async function submit(event: FormEvent) {
    event.preventDefault();
    const unitPrice = parseAmount(price);
    const count = Number(quantity);
    if (!email.includes("@")) return setProblem(t("order.invalidEmail"));
    if (!sku.trim()) return setProblem(t("order.needSku"));
    if (!Number.isInteger(count) || count < 1) return setProblem(t("order.badQuantity"));
    if (unitPrice === undefined) return setProblem(t("order.badPrice"));
    setProblem(undefined);
    const placed = await start({ customerId: customerId(), customerEmail: email.trim(), lines: [{ sku: sku.trim(), quantity: count, unitPrice }] });
    if (placed) onStarted(placed.orderId);
  }

  async function restock() {
    const target = sku.trim();
    if (!target) return setProblem(t("order.needSkuRestock"));
    setProblem(undefined);
    try {
      const result = await api.inventory.PUT("/stock/{sku}", { params: { path: { sku: target }, header: {} }, body: { available: 10 } });
      if (result.data) setStock(t("order.stockLevel", { sku: result.data.sku, available: result.data.available }));
      else setProblem(t("order.restockFailed"));
    } catch (e) {
      setProblem(explain(e));
    }
  }

  return (
    <>
      <p className="eyebrow">{t("order.eyebrow")}</p>
      <h1>{t("order.formTitle")}</h1>
      <p className="lede">{t("order.formLede")}</p>
      <section className="card" aria-label={t("order.formLabel")}>
        <form onSubmit={submit} noValidate>
          <div className="stack">
            <label className="stack">
              <span className="fl">{t("order.email")}</span>
              <input className="field" type="email" aria-label={t("order.email")} placeholder={t("order.email")} value={email} onChange={(e) => setEmail(e.target.value)} />
            </label>
            <label className="stack">
              <span className="fl">{t("order.sku")}</span>
              <input className="field" aria-label={t("order.sku")} placeholder={t("order.sku")} value={sku} onChange={(e) => setSku(e.target.value)} />
            </label>
            <div className="row">
              <label className="stack">
                <span className="fl">{t("order.quantity")}</span>
                <input className="field" inputMode="numeric" aria-label={t("order.quantity")} placeholder={t("order.quantity")} value={quantity} onChange={(e) => setQuantity(e.target.value)} />
              </label>
              <label className="stack">
                <span className="fl">{t("order.price")}</span>
                <input className="field" inputMode="decimal" aria-label={t("order.price")} placeholder={t("order.price")} value={price} onChange={(e) => setPrice(e.target.value)} />
              </label>
            </div>
          </div>
          <div className="row" style={{ marginTop: 16 }}>
            <button className="pill" type="submit" disabled={busy}>{busy ? t("common.sending") : t("order.submit")}</button>
            <button className="ghost" type="button" onClick={() => void restock()}>{t("order.restock")}</button>
          </div>
        </form>
        <p className="note">{t("order.note")}</p>
        {stock && <p className="note" aria-live="polite">{stock}</p>}
        {(problem ?? error) && <p className="error" role="alert">{problem ?? error}</p>}
      </section>
    </>
  );
}

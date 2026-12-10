import { useState, type FormEvent } from "react";
import { explain, messageFor } from "../../lib/errors";
import { t } from "../../lib/i18n";
import type { OrdersApi } from "../../lib/lab";

interface Level {
  sku: string;
  available: number;
}

export function StockScreen({ api }: { api: Pick<OrdersApi, "inventory"> }) {
  const [sku, setSku] = useState("SKU-DEMO");
  const [level, setLevel] = useState<Level>();
  const [target, setTarget] = useState("10");
  const [error, setError] = useState<string>();
  const [busy, setBusy] = useState(false);

  async function look(event?: FormEvent) {
    event?.preventDefault();
    const name = sku.trim();
    if (!name) return setError(t("stock.needSku"));
    setBusy(true);
    setError(undefined);
    try {
      const result = await api.inventory.GET("/stock/{sku}", { params: { path: { sku: name }, header: {} } });
      if (result.data) setLevel(result.data);
      else setError(messageFor(result.error));
    } catch (e) {
      setError(explain(e));
    } finally {
      setBusy(false);
    }
  }

  async function save() {
    const name = sku.trim();
    const available = Number(target);
    if (!name) return setError(t("stock.needSku"));
    if (!Number.isInteger(available) || available < 0) return setError(t("stock.badQuantity"));
    setBusy(true);
    setError(undefined);
    try {
      const result = await api.inventory.PUT("/stock/{sku}", { params: { path: { sku: name }, header: {} }, body: { available } });
      if (result.data) setLevel(result.data);
      else setError(messageFor(result.error));
    } catch (e) {
      setError(explain(e));
    } finally {
      setBusy(false);
    }
  }

  return (
    <>
      <p className="eyebrow">{t("stock.eyebrow")}</p>
      <h1>{t("stock.title")}</h1>
      <p className="lede">{t("stock.lede")}</p>
      <section className="card" aria-label={t("stock.cardLabel")}>
        <form onSubmit={look} className="row" noValidate>
          <input className="field" aria-label={t("order.sku")} placeholder={t("order.sku")} value={sku} onChange={(e) => setSku(e.target.value)} />
          <button className="ghost" type="submit" disabled={busy}>{t("stock.look")}</button>
        </form>
        {level && (
          <p className="balance" data-testid="stock-available" style={{ marginTop: 24 }}>
            {level.available}
            <span className="note" style={{ fontSize: 15, marginLeft: 10 }}>{level.available === 1 ? t("stock.unitOf") : t("stock.unitsOf")} {level.sku}</span>
          </p>
        )}
        <div className="row" style={{ marginTop: 18 }}>
          <input className="field" inputMode="numeric" aria-label={t("stock.newQuantity")} placeholder={t("stock.newQuantity")} value={target} onChange={(e) => setTarget(e.target.value)} />
          <button className="pill" type="button" onClick={() => void save()} disabled={busy}>{t("stock.set")}</button>
        </div>
        {error && <p className="error" role="alert">{error}</p>}
      </section>
    </>
  );
}

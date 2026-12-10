import { useState, type FormEvent } from "react";
import { explain, messageFor } from "../../lib/errors";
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
    if (!name) return setError("Informe o SKU.");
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
    if (!name) return setError("Informe o SKU.");
    if (!Number.isInteger(available) || available < 0) return setError("A quantidade precisa ser um número inteiro, zero ou maior.");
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
      <p className="eyebrow">Estoque</p>
      <h1>Quanto há de cada item</h1>
      <p className="lede">O estoque decide se um pedido segue ou é cancelado. Ajuste aqui e faça um pedido para ver o efeito.</p>
      <section className="card" aria-label="Estoque">
        <form onSubmit={look} className="row" noValidate>
          <input className="field" aria-label="SKU" placeholder="SKU" value={sku} onChange={(e) => setSku(e.target.value)} />
          <button className="ghost" type="submit" disabled={busy}>Consultar</button>
        </form>
        {level && (
          <p className="balance" data-testid="stock-available" style={{ marginTop: 24 }}>
            {level.available}
            <span className="note" style={{ fontSize: 15, marginLeft: 10 }}>{level.available === 1 ? "unidade de" : "unidades de"} {level.sku}</span>
          </p>
        )}
        <div className="row" style={{ marginTop: 18 }}>
          <input className="field" inputMode="numeric" aria-label="Nova quantidade" placeholder="Nova quantidade" value={target} onChange={(e) => setTarget(e.target.value)} />
          <button className="pill" type="button" onClick={() => void save()} disabled={busy}>Definir estoque</button>
        </div>
        {error && <p className="error" role="alert">{error}</p>}
      </section>
    </>
  );
}

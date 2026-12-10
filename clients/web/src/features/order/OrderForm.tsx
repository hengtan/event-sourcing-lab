import { useCallback, useState, type FormEvent } from "react";
import { explain } from "../../lib/errors";
import type { OrdersApi } from "../../lib/lab";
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
    if (!email.includes("@")) return setProblem("Informe um e-mail válido.");
    if (!sku.trim()) return setProblem("Informe o SKU do produto.");
    if (!Number.isInteger(count) || count < 1) return setProblem("A quantidade precisa ser um número inteiro maior que zero.");
    if (unitPrice === undefined) return setProblem("Informe um preço maior que zero.");
    setProblem(undefined);
    const placed = await start({ customerId: customerId(), customerEmail: email.trim(), lines: [{ sku: sku.trim(), quantity: count, unitPrice }] });
    if (placed) onStarted(placed.orderId);
  }

  async function restock() {
    const target = sku.trim();
    if (!target) return setProblem("Informe o SKU antes de repor o estoque.");
    setProblem(undefined);
    try {
      const result = await api.inventory.PUT("/stock/{sku}", { params: { path: { sku: target }, header: {} }, body: { available: 10 } });
      if (result.data) setStock(`Estoque de ${result.data.sku}: ${result.data.available} unidades.`);
      else setProblem("Não foi possível repor o estoque.");
    } catch (e) {
      setProblem(explain(e));
    }
  }

  return (
    <>
      <p className="eyebrow">Pedido</p>
      <h1>Fazer um pedido</h1>
      <p className="lede">Uma coreografia. Nenhum serviço manda no outro: estoque, pagamento, antifraude, nota fiscal e aviso reagem em cadeia.</p>
      <section className="card" aria-label="Novo pedido">
        <form onSubmit={submit} noValidate>
          <div className="stack">
            <label className="stack">
              <span className="fl">E-mail do cliente</span>
              <input className="field" type="email" aria-label="E-mail do cliente" placeholder="E-mail do cliente" value={email} onChange={(e) => setEmail(e.target.value)} />
            </label>
            <label className="stack">
              <span className="fl">SKU</span>
              <input className="field" aria-label="SKU" placeholder="SKU" value={sku} onChange={(e) => setSku(e.target.value)} />
            </label>
            <div className="row">
              <label className="stack">
                <span className="fl">Quantidade</span>
                <input className="field" inputMode="numeric" aria-label="Quantidade" placeholder="Quantidade" value={quantity} onChange={(e) => setQuantity(e.target.value)} />
              </label>
              <label className="stack">
                <span className="fl">Preço unitário</span>
                <input className="field" inputMode="decimal" aria-label="Preço unitário" placeholder="Preço unitário" value={price} onChange={(e) => setPrice(e.target.value)} />
              </label>
            </div>
          </div>
          <div className="row" style={{ marginTop: 16 }}>
            <button className="pill" type="submit" disabled={busy}>{busy ? "Enviando" : "Fazer o pedido"}</button>
            <button className="ghost" type="button" onClick={() => void restock()}>Repor estoque (10)</button>
          </div>
        </form>
        <p className="note">Sem estoque, o pedido é cancelado e nada é cobrado. Reponha o estoque para ver o caminho feliz.</p>
        {stock && <p className="note" aria-live="polite">{stock}</p>}
        {(problem ?? error) && <p className="error" role="alert">{problem ?? error}</p>}
      </section>
    </>
  );
}

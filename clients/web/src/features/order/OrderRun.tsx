import { formatMoney } from "../../lib/money";
import type { OrdersApi } from "../../lib/lab";
import { Reactions } from "./Reactions";
import { headline, isSettled, reasonText } from "./model";
import { useOrder } from "./useOrder";

interface Props {
  api: OrdersApi;
  id: string;
  wait?: (ms: number) => Promise<void>;
}

export function OrderRun({ api, id, wait }: Props) {
  const { value, error, polling, refresh } = useOrder(api, id, wait);
  const why = reasonText(value?.order.reason);
  const settled = value ? isSettled(value) : false;

  return (
    <>
      <p className="eyebrow">Pedido</p>
      <h1>{value ? headline(value.order.status) : "Carregando"}</h1>
      <p className="lede mono">{id}</p>
      <section className="card" aria-label="Pedido">
        {value ? (
          <>
            <p className="balance" data-testid="order-total">{formatMoney(value.order.total)}</p>
            {why && <p className="note">{why}</p>}
          </>
        ) : error ? null : (
          <p className="note">Buscando o pedido…</p>
        )}
        {error && <p className="error" role="alert">{error}</p>}
      </section>
      {value && (
        <section className="card" aria-label="Coreografia">
          <h2>Quem já reagiu</h2>
          <p className="note" style={{ marginTop: 0, marginBottom: 8 }}>Não há maestro. Cada serviço reage ao que aconteceu e publica o seu próprio evento.</p>
          <Reactions snapshot={value} />
          {!settled && !error && <p className="note" aria-live="polite">{polling ? "Acompanhando os serviços…" : "Os serviços ainda não terminaram."}</p>}
          {!settled && !error && !polling && (
            <div className="row" style={{ marginTop: 14 }}>
              <button className="ghost" type="button" onClick={() => void refresh()}>Atualizar agora</button>
            </div>
          )}
        </section>
      )}
    </>
  );
}

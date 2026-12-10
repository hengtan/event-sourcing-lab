import { useCallback } from "react";
import type { TransfersApi } from "../../lib/lab";
import { useWatch } from "../../lib/poll";
import { SagaTimeline } from "./SagaTimeline";
import { failureText, headline, isFinal, outcome, type TransferView } from "./model";

interface Props {
  api: TransfersApi;
  id: string;
  wait?: (ms: number) => Promise<void>;
}

export function TransferRun({ api, id, wait }: Props) {
  const read = useCallback(async (): Promise<TransferView> => {
    const result = await api.transfers.GET("/transfers/{id}", { params: { path: { id }, header: {} } });
    if (!result.data) throw result.error;
    return result.data;
  }, [api, id]);
  const { value, error, settled, polling, refresh } = useWatch(read, isFinal, wait);
  const status = value?.status;
  const why = failureText(value?.failureReason);

  return (
    <>
      <p className="eyebrow">Transferência</p>
      <h1>{value ? headline(value.status) : "Carregando"}</h1>
      <p className="lede mono">{id}</p>
      <section className="card" aria-label="Saga">
        {value ? (
          <>
            <p className="outcome" data-status={status}>{outcome(value.status)}</p>
            <SagaTimeline history={value.history} running={!settled} />
            {why && <p className="note">{why}</p>}
            {!settled && !error && <p className="note" aria-live="polite">{polling ? "Acompanhando a saga…" : "A saga ainda não terminou."}</p>}
            {!settled && !error && !polling && (
              <div className="row" style={{ marginTop: 14 }}>
                <button className="ghost" type="button" onClick={() => void refresh()}>Atualizar agora</button>
              </div>
            )}
          </>
        ) : error ? null : (
          <p className="note">Buscando a transferência…</p>
        )}
        {error && <p className="error" role="alert">{error}</p>}
      </section>
    </>
  );
}


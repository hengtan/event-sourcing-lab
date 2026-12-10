import { useCallback } from "react";
import type { TransfersApi } from "../../lib/lab";
import { t } from "../../lib/i18n";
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
      <p className="eyebrow">{t("transfer.eyebrow")}</p>
      <h1>{value ? headline(value.status) : t("common.loading")}</h1>
      <p className="lede mono">{id}</p>
      <section className="card" aria-label={t("transfer.cardLabel")}>
        {value ? (
          <>
            <p className="outcome" data-status={status}>{outcome(value.status)}</p>
            <SagaTimeline history={value.history} running={!settled} />
            {why && <p className="note">{why}</p>}
            {!settled && !error && <p className="note" aria-live="polite">{polling ? t("transfer.following") : t("transfer.notDone")}</p>}
            {!settled && !error && !polling && (
              <div className="row" style={{ marginTop: 14 }}>
                <button className="ghost" type="button" onClick={() => void refresh()}>{t("common.refreshNow")}</button>
              </div>
            )}
          </>
        ) : error ? null : (
          <p className="note">{t("transfer.fetching")}</p>
        )}
        {error && <p className="error" role="alert">{error}</p>}
      </section>
    </>
  );
}


import { t } from "../../lib/i18n";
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
      <p className="eyebrow">{t("order.eyebrow")}</p>
      <h1>{value ? headline(value.order.status) : t("common.loading")}</h1>
      <p className="lede mono">{id}</p>
      <section className="card" aria-label={t("order.cardLabel")}>
        {value ? (
          <>
            <p className="balance" data-testid="order-total">{formatMoney(value.order.total)}</p>
            {why && <p className="note">{why}</p>}
          </>
        ) : error ? null : (
          <p className="note">{t("order.fetching")}</p>
        )}
        {error && <p className="error" role="alert">{error}</p>}
      </section>
      {value && (
        <section className="card" aria-label={t("order.reactionsLabel")}>
          <h2>{t("order.reactedTitle")}</h2>
          <p className="note" style={{ marginTop: 0, marginBottom: 8 }}>{t("order.reactedNote")}</p>
          <Reactions snapshot={value} />
          {!settled && !error && <p className="note" aria-live="polite">{polling ? t("order.following") : t("order.notDone")}</p>}
          {!settled && !error && !polling && (
            <div className="row" style={{ marginTop: 14 }}>
              <button className="ghost" type="button" onClick={() => void refresh()}>{t("common.refreshNow")}</button>
            </div>
          )}
        </section>
      )}
    </>
  );
}

import { t } from "../../lib/i18n";
import type { OrdersApi } from "../../lib/lab";
import { Amount, Badge, Button, Card, CardBody, CardHeader, Description, Notice, PageGrid, PageHeader, Skeleton } from "../../ui";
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

  const aside = (
    <Card aria-label={t("order.cardLabel")}>
      <CardHeader title={t("order.summary")} />
      <CardBody>
        {value ? (
          <>
            <div className="order-total">
              <span className="order-total-label">{t("order.total")}</span>
              <Amount value={value.order.total} size="xl" testId="order-total" />
            </div>
            {why && <Notice tone="info">{why}</Notice>}
            <Description items={[{ term: t("order.reference"), value: id, mono: true }, { term: t("transfer.status"), value: <Badge tone={value.order.status === "Completed" ? "ok" : value.order.status === "Cancelled" ? "err" : "accent"} dot>{headline(value.order.status)}</Badge> }]} />
          </>
        ) : error ? null : (
          <>
            <Skeleton width={160} height={30} />
            <span className="sr" role="status">{t("order.fetching")}</span>
          </>
        )}
        {error && <Notice tone="error">{error}</Notice>}
      </CardBody>
    </Card>
  );

  return (
    <>
      <PageHeader title={value ? headline(value.order.status) : t("common.loading")} description={t("order.reactedNote")} />
      <PageGrid aside={aside}>
        <Card aria-label={t("order.reactionsLabel")}>
          <CardHeader title={t("order.reactedTitle")} />
          <CardBody>
            {value ? <Reactions snapshot={value} /> : <><Skeleton height={20} /><Skeleton height={20} /><Skeleton height={20} /></>}
            {value && !settled && !error && <p className="following" aria-live="polite">{polling ? t("order.following") : t("order.notDone")}</p>}
            {value && !settled && !error && !polling && <div><Button onClick={() => void refresh()}>{t("common.refreshNow")}</Button></div>}
          </CardBody>
        </Card>
      </PageGrid>
    </>
  );
}

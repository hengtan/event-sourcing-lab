import { useCallback } from "react";
import type { TransfersApi } from "../../lib/lab";
import { t } from "../../lib/i18n";
import { useWatch } from "../../lib/poll";
import { Badge, Button, Card, CardBody, CardHeader, Description, Notice, PageGrid, PageHeader, Skeleton, type Tone } from "../../ui";
import { SagaTimeline } from "./SagaTimeline";
import { failureText, headline, isFinal, outcome, type TransferView } from "./model";

interface Props {
  api: TransfersApi;
  id: string;
  wait?: (ms: number) => Promise<void>;
}

const toneOf = (status: string): Tone => (status === "Completed" ? "ok" : status === "Compensated" ? "warn" : status === "NeedsAttention" ? "err" : "accent");

export function TransferRun({ api, id, wait }: Props) {
  const read = useCallback(async (): Promise<TransferView> => {
    const result = await api.transfers.GET("/transfers/{id}", { params: { path: { id }, header: {} } });
    if (!result.data) throw result.error;
    return result.data;
  }, [api, id]);
  const { value, error, settled, polling, refresh } = useWatch(read, isFinal, wait);
  const status = value?.status;
  const why = failureText(value?.failureReason);

  const aside = (
    <Card aria-label={t("transfer.details")}>
      <CardHeader title={t("transfer.details")} />
      <CardBody>
        <Description
          items={[
            { term: t("transfer.reference"), value: id, mono: true },
            { term: t("transfer.status"), value: value ? <Badge tone={toneOf(value.status)} dot>{headline(value.status)}</Badge> : <Skeleton width={90} height={18} /> },
          ]}
        />
      </CardBody>
    </Card>
  );

  return (
    <>
      <PageHeader title={value ? headline(value.status) : t("common.loading")} description={value ? <span data-status={status} className="outcome">{outcome(value.status)}</span> : undefined} />
      <PageGrid aside={aside}>
        <Card aria-label={t("transfer.cardLabel")}>
          <CardBody>
            {value ? (
              <>
                <SagaTimeline history={value.history} running={!settled} />
                {why && <Notice tone="info">{why}</Notice>}
                {!settled && !error && <p className="following" aria-live="polite">{polling ? t("transfer.following") : t("transfer.notDone")}</p>}
                {!settled && !error && !polling && <div><Button onClick={() => void refresh()}>{t("common.refreshNow")}</Button></div>}
              </>
            ) : error ? null : (
              <>
                <Skeleton width="60%" height={16} />
                <Skeleton width="40%" height={16} />
                <span className="sr" role="status">{t("transfer.fetching")}</span>
              </>
            )}
            {error && <Notice tone="error">{error}</Notice>}
          </CardBody>
        </Card>
      </PageGrid>
    </>
  );
}

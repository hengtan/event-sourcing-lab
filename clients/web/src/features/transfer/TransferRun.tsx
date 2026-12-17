import { ArrowLeftRight, Check, ListOrdered, LoaderCircle, TriangleAlert, Undo2, Receipt } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import type { TransferState } from "@lab/api-client";
import type { AccountsApi, LabStreams, TransfersApi } from "../../lib/lab";
import { useDetailsShown } from "../../lib/claims";
import { t } from "../../lib/i18n";
import { useWatch } from "../../lib/poll";
import { useStream, type StreamOpener } from "../../lib/useStream";
import { Amount, Badge, Button, CopyButton, Description, ErrorState, Notice, PageGrid, PageHeader, Section, Skeleton, type Tone } from "../../ui";
import { maskOf } from "../account/useAccounts";
import { draftOf } from "./draft";
import { SagaLog } from "./SagaLog";
import { SagaTimeline } from "./SagaTimeline";
import { dateTimeOf, failureText, headline, isFinal, outcome, type TransferView } from "./model";
import { Barcode, ReceiptSheet, ReceiptTools, usePrintMoment } from "./ReceiptPaper";
import { receiptKeyOf, type ReceiptSource } from "./receipt";

interface Props {
  api: TransfersApi & Partial<AccountsApi>;
  id: string;
  wait?: (ms: number) => Promise<void>;
  streams?: LabStreams;
}

const toneOf = (status: string): Tone => (status === "Completed" ? "ok" : status === "Compensated" ? "warn" : status === "NeedsAttention" ? "err" : "accent");

function Mark({ status }: { status: string }) {
  const Icon = status === "Completed" ? Check : status === "Compensated" ? Undo2 : status === "NeedsAttention" ? TriangleAlert : LoaderCircle;
  return (
    <span className="receipt-mark" data-status={status} aria-hidden="true">
      <Icon size={24} className={status === "Completed" || status === "Compensated" || status === "NeedsAttention" ? undefined : "spin"} />
    </span>
  );
}

function useCurrency(api: Props["api"], known: string | undefined, accountIds: readonly (string | null | undefined)[]): string | undefined {
  const [found, setFound] = useState<string>();
  const key = accountIds.join("|");
  useEffect(() => {
    if (known || !api.accounts) return;
    let alive = true;
    void (async () => {
      for (const account of accountIds) {
        if (!account) continue;
        try {
          const result = await api.accounts!.GET("/accounts/{id}/ledger", { params: { path: { id: account }, header: {} } });
          if (result.data?.currency) {
            if (alive) setFound(result.data.currency);
            return;
          }
        } catch {
          continue;
        }
      }
    })();
    return () => {
      alive = false;
    };
  }, [api, known, key]);
  return known ?? found;
}

export function TransferRun({ api, id, wait, streams }: Props) {
  const read = useCallback(async (): Promise<TransferView> => {
    const result = await api.transfers.GET("/transfers/{id}", { params: { path: { id }, header: {} } });
    if (!result.data) throw result.error;
    return result.data;
  }, [api, id]);
  const [streaming, setStreaming] = useState(false);
  const { value, error, settled, polling, refresh, pull } = useWatch(read, isFinal, wait, streaming);
  const seen = useRef(-1);
  useEffect(() => {
    seen.current = -1;
  }, [id]);
  const open = useMemo<StreamOpener<TransferState> | undefined>(() => (streams ? (events) => streams.transfer(id, events) : undefined), [streams, id]);
  const live = useStream(open, (state) => {
    if (state.revision <= seen.current) return;
    seen.current = state.revision;
    void pull();
  });
  const wasLive = useRef(false);
  useEffect(() => {
    setStreaming(live === "live");
    if (live === "live") wasLive.current = true;
    else if (live === "polling" && wasLive.current) {
      wasLive.current = false;
      void refresh();
    }
  }, [live, refresh]);
  const status = value?.status;
  const why = failureText(value?.failureReason);
  const draft = draftOf(id);
  const from = value?.fromAccountId ?? draft?.fromAccountId;
  const to = value?.toAccountId ?? draft?.toAccountId;
  const amount = value?.amount ?? draft?.amount;
  const startedAt = value?.startedAt ?? draft?.startedAt;
  const currency = useCurrency(api, draft?.currency, [from, to]);
  const when = startedAt ? dateTimeOf(startedAt, currency) : undefined;
  const moved = status === "Completed";
  const details = useDetailsShown();
  const [log, setLog] = useState(false);
  const logOpener = useRef<HTMLButtonElement>(null);
  const entries = value?.history.length ?? 0;
  const final = value !== undefined && isFinal(value);
  const receipt = (generatedAt: Date): ReceiptSource | undefined => (value ? { transfer: value, amount, currency, from, to, startedAt, generatedAt } : undefined);
  const [printedAt, print] = usePrintMoment(final);
  const sheet = final && printedAt ? receipt(printedAt) : undefined;

  const aside = (
    <Section title={t("transfer.receipt")} first>
      {value?.receiptCode && (
        <div className="receipt-id">
          <span className="receipt-label">{t("transfer.receiptCode")}</span>
          <span className="receipt-id-row"><code className="mono" data-testid="receipt-code">{value.receiptCode}</code><CopyButton value={value.receiptCode} label={t("transfer.copyCode")} /></span>
        </div>
      )}
      <div className="receipt-id">
        <span className="receipt-label">{t("transfer.operationId")}</span>
        <span className="receipt-id-row"><code className="mono" data-testid="operation-id">{id}</code><CopyButton value={id} label={t("transfer.copyId")} /></span>
      </div>
      {final && value && (
        <>
          <Barcode code={receiptKeyOf(value)} />
          <ReceiptTools source={() => receipt(new Date())!} onPrint={print} />
        </>
      )}
      <Description
        items={[
          ...(from && to ? [{ term: t("transfer.from"), value: maskOf(from) }, { term: t("transfer.to"), value: maskOf(to) }] : []),
          { term: t("transfer.fee"), value: t("transfer.noFee") },
          { term: t("transfer.arrival"), value: t("transfer.instant") },
          { term: t("transfer.status"), value: value ? <Badge tone={toneOf(value.status)} dot>{headline(value.status)}</Badge> : <Skeleton width={90} height={18} /> },
        ]}
      />
      <div className="receipt-actions">
        {from && <Button variant="primary" size="lg" block icon={Receipt} onClick={() => (window.location.hash = `/accounts/${from}`)}>{t("transfer.viewStatement")}</Button>}
        <Button variant={from ? "secondary" : "primary"} size="lg" block icon={ArrowLeftRight} onClick={() => (window.location.hash = "/transfers")}>{t("transfer.again")}</Button>
      </div>
    </Section>
  );

  return (
    <>
      <PageHeader title={value ? headline(value.status) : t("common.loading")} description={value ? <span data-status={status} className="outcome">{outcome(value.status)}</span> : undefined} />
      <PageGrid aside={aside}>
        {value && (
          <section className="receipt-hero" aria-label={t("transfer.cardLabel")}>
            <div className="receipt-top">
              <Mark status={value.status} />
              <span className="receipt-label">{moved ? t("transfer.valueSent") : t("transfer.valueSending")}</span>
            </div>
            {amount !== undefined && amount !== null && <Amount value={amount} currency={currency} size="display" testId="transfer-amount" />}
            {from && to && <p className="receipt-line">{t("transfer.sentLine", { from: maskOf(from), to: maskOf(to), when: when ?? "" })}</p>}
          </section>
        )}
        <Section title={t("transfer.stepByStep")} first={!value} lead={t("transfer.stepsLead")}>
          {value ? (
            <>
              <SagaTimeline history={value.history} steps={value.steps} running={!settled} currency={currency} />
              {details && entries > 0 && (
                <div>
                  <Button ref={logOpener} variant="link" icon={ListOrdered} onClick={() => setLog(true)} data-testid="saga-log-open">{entries === 1 ? t("transfer.logOpenOne") : t("transfer.logOpen", { count: entries })}</Button>
                </div>
              )}
              {why && <Notice tone="info">{why}</Notice>}
              {!settled && !error && <p className="following" aria-live="polite">{polling || streaming ? t("transfer.following") : t("transfer.notDone")}</p>}
              {!settled && !error && !polling && !streaming && <div><Button onClick={() => void refresh()}>{t("common.refreshNow")}</Button></div>}
            </>
          ) : error ? (
            <ErrorState onRetry={() => void refresh()}>{error}</ErrorState>
          ) : (
            <>
              <Skeleton width="60%" height={16} />
              <Skeleton width="40%" height={16} />
              <span className="sr" role="status">{t("transfer.fetching")}</span>
            </>
          )}
          {value && error && <Notice tone="error">{error}</Notice>}
        </Section>
      </PageGrid>
      {sheet && <ReceiptSheet {...sheet} />}
      {value && details && <SagaLog open={log} onOpenChange={setLog} history={value.history} steps={value.steps} correlationId={value.correlationId} currency={currency} onCloseAutoFocus={(event) => { event.preventDefault(); logOpener.current?.focus(); }} />}
    </>
  );
}

import { ArrowUpDown } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState, type FormEvent } from "react";
import type { AccountsApi, TransfersApi } from "../../lib/lab";
import { messageFor } from "../../lib/errors";
import { t } from "../../lib/i18n";
import { currencySymbol, formatMoney, isAccountId, localeFor, parseAmount, toCents } from "../../lib/money";
import type { KnownAccount } from "../../lib/storage";
import { useStart } from "../../lib/useStart";
import { Button, ErrorState, Input, MoneyInput, Notice, PageGrid, PageHeader, Select, Skeleton, type SelectOption } from "../../ui";
import { maskOf, useAccountRows } from "../account/useAccounts";
import { rememberDraft } from "./draft";
import { ReviewSheet } from "./ReviewSheet";
import { QUEUE_HEADER, queuedFrom, ticketFrom, type QueueTicket } from "./waitingRoom";

interface Input {
  fromAccountId: string;
  toAccountId: string;
  amount: number;
}

interface Props {
  api: TransfersApi & Partial<AccountsApi>;
  known: readonly KnownAccount[];
  from?: string;
  onStarted: (transferId: string) => void;
  wait?: (ms: number) => Promise<void>;
  now?: () => number;
}

const sleep = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms));

const OTHER = "other";

const STALE_AFTER_MS = 60_000;

export function TransferForm({ api, known, from: preset, onStarted, wait = sleep, now = Date.now }: Props) {
  const { rows, loading, failed, retry } = useAccountRows(api, known);
  const own = useMemo(() => rows.filter((r) => r.own), [rows]);
  const hasOwn = own.length > 0;
  const [source, setSource] = useState(preset ?? "");
  const [target, setTarget] = useState("");
  const [other, setOther] = useState("");
  const [value, setValue] = useState("");
  const [problem, setProblem] = useState<string>();
  const [reviewing, setReviewing] = useState(false);

  const sourceId = (hasOwn ? (source || own[0]?.id || "") : source).trim().toLowerCase();
  const targetChoice = hasOwn ? (target || own.find((r) => r.id !== sourceId)?.id || OTHER) : "";
  const targetId = (hasOwn ? (targetChoice === OTHER ? other : targetChoice) : target).trim().toLowerCase();
  const sourceRow = own.find((r) => r.id === sourceId);
  const targetRow = own.find((r) => r.id === targetId);
  const currency = sourceRow?.currency;
  const amount = parseAmount(value);

  const queueToken = useRef<string | undefined>(undefined);
  const [ticket, setTicket] = useState<QueueTicket>();
  const [queueProblem, setQueueProblem] = useState<string>();
  const [left, setLeft] = useState(false);

  const send = useCallback(
    async (input: Input, key: string) => {
      const token = queueToken.current;
      const result = await api.transfers.POST("/transfers", { params: { header: token ? { "Idempotency-Key": key, [QUEUE_HEADER]: token } : { "Idempotency-Key": key } }, body: input });
      const queued = result.error ? queuedFrom(result.error) : undefined;
      if (queued || result.error) {
        queueToken.current = queued?.token;
        setTicket(queued);
      }
      return result;
    },
    [api],
  );
  const { start, busy, error, clear } = useStart(send);

  const option = (r: (typeof own)[number]): SelectOption => ({
    value: r.id,
    label: `${t("picker.current")} ${maskOf(r.id)}`,
    detail: r.balance === undefined ? undefined : t("transfer.available", { amount: formatMoney(r.balance, r.currency) }),
  });
  const fromOptions = own.map(option);
  const toOptions: SelectOption[] = [...own.filter((r) => r.id !== sourceId).map(option), { value: OTHER, label: t("transfer.someoneElse"), detail: t("transfer.someoneElseHint") }];
  const canSwap = hasOwn && targetRow !== undefined && sourceRow !== undefined;

  function review(event: FormEvent) {
    event.preventDefault();
    if (!isAccountId(sourceId) || !isAccountId(targetId)) return setProblem(t("transfer.needBoth"));
    if (sourceId === targetId) return setProblem(t("transfer.same"));
    if (amount === undefined) return setProblem(t("transfer.needAmount"));
    if (sourceRow?.balance !== undefined && toCents(amount) > toCents(sourceRow.balance)) return setProblem(t("error.account.insufficient_funds"));
    setProblem(undefined);
    setReviewing(true);
  }

  async function confirm() {
    if (amount === undefined) return;
    setQueueProblem(undefined);
    setLeft(false);
    const started = await start({ fromAccountId: sourceId, toAccountId: targetId, amount });
    if (!started) return;
    queueToken.current = undefined;
    setTicket(undefined);
    rememberDraft(started.transferId, { fromAccountId: sourceId, toAccountId: targetId, amount, currency, startedAt: new Date().toISOString() });
    setReviewing(false);
    onStarted(started.transferId);
  }

  const confirmRef = useRef(confirm);
  confirmRef.current = confirm;

  useEffect(() => {
    if (!ticket || ticket.state !== "waiting") return;
    let live = true;
    void (async () => {
      await wait(ticket.pollAfterSeconds * 1000);
      if (!live) return;
      try {
        const result = await api.transfers.GET("/transfers/waiting-room", { params: { header: { [QUEUE_HEADER]: ticket.token } } });
        if (!live) return;
        if (result.data) {
          const next = ticketFrom(ticket.token, result.data);
          setTicket(next);
          if (next.state !== "waiting") void confirmRef.current();
        } else if (result.response.status === 403 || result.response.status === 410) {
          queueToken.current = undefined;
          setTicket(undefined);
          setQueueProblem(messageFor(result.error));
        } else {
          setTicket({ ...ticket });
        }
      } catch {
        if (live) setTicket({ ...ticket });
      }
    })();
    return () => {
      live = false;
    };
  }, [ticket, api, wait]);

  function leaveQueue() {
    queueToken.current = undefined;
    setTicket(undefined);
    setQueueProblem(undefined);
    setLeft(true);
    clear();
  }

  function onSheetChange(open: boolean) {
    if (!open && ticket) leaveQueue();
    setReviewing(open);
  }

  const sheetError = ticket ? undefined : (queueProblem ?? error);

  const after = (balance: number | undefined, sign: 1 | -1): number | undefined => (balance === undefined || amount === undefined ? undefined : (toCents(balance) + sign * toCents(amount)) / 100);

  const remaining = after(sourceRow?.balance, -1);
  const readAt = sourceRow?.readAt;
  const stale = remaining !== undefined && readAt !== undefined && now() - readAt > STALE_AFTER_MS;
  const amountHint =
    sourceRow === undefined ? undefined : (
      <span className="hint-lines" data-testid="amount-hint">
        {sourceRow.balance !== undefined && <span>{t("transfer.available", { amount: formatMoney(sourceRow.balance, sourceRow.currency) })}</span>}
        {remaining !== undefined && remaining >= 0 && <span data-testid="amount-after">{t("transfer.afterThis", { amount: formatMoney(remaining, currency) })}</span>}
        {remaining !== undefined && remaining < 0 && <span className="hint-short" data-testid="amount-short">{t("transfer.short", { amount: formatMoney(-remaining, currency) })}</span>}
        {stale && readAt !== undefined && <span data-testid="amount-read-at">{t("transfer.readAt", { time: new Date(readAt).toLocaleTimeString(localeFor(currency), { hour: "2-digit", minute: "2-digit" }) })}</span>}
      </span>
    );

  return (
    <>
      <PageHeader title={t("transfer.formTitle")} description={t("transfer.formLede")} />
      <PageGrid>
        {failed && !loading ? (
          <ErrorState onRetry={retry} />
        ) : (
          <form onSubmit={review} noValidate className="stack stack-4" aria-label={t("transfer.formLabel")}>
            {loading ? (
              <>
                <Skeleton height={56} />
                <Skeleton height={56} />
              </>
            ) : hasOwn ? (
              <>
                <Select label={t("transfer.fromLabel")} value={sourceId} onValueChange={setSource} options={fromOptions} />
                <div className="swap-row">
                  {canSwap && (
                    <Button variant="link" icon={ArrowUpDown} onClick={() => { setSource(targetId); setTarget(sourceId); }}>{t("transfer.swap")}</Button>
                  )}
                </div>
                <Select label={t("transfer.toLabel")} value={targetChoice} onValueChange={setTarget} options={toOptions} />
                {targetChoice === OTHER && <Input label={t("transfer.otherLabel")} value={other} onChange={(e) => setOther(e.target.value)} placeholder={t("picker.pastePlaceholder")} autoComplete="off" />}
              </>
            ) : (
              <>
                <Input label={t("transfer.fromLabel")} value={source} onChange={(e) => setSource(e.target.value)} autoComplete="off" />
                <Input label={t("transfer.toLabel")} value={target} onChange={(e) => setTarget(e.target.value)} autoComplete="off" />
              </>
            )}
            <MoneyInput large label={t("transfer.amount")} currency={currencySymbol(currency)} placeholder={t("common.zeroAmount")} value={value} onChange={(e) => setValue(e.target.value)} hint={amountHint} />
            <div>
              <Button variant="primary" size="lg" type="submit">{t("transfer.review")}</Button>
            </div>
            {(problem ?? (reviewing || ticket ? undefined : (queueProblem ?? error))) && <Notice tone="error">{problem ?? queueProblem ?? error}</Notice>}
          </form>
        )}
      </PageGrid>
      {amount !== undefined && isAccountId(sourceId) && isAccountId(targetId) && (
        <ReviewSheet
          open={reviewing}
          onOpenChange={onSheetChange}
          amount={amount}
          currency={currency}
          from={{ id: sourceId, balanceAfter: after(sourceRow?.balance, -1) }}
          to={{ id: targetId, balanceAfter: after(targetRow?.balance, 1) }}
          busy={busy}
          error={sheetError}
          queue={ticket}
          left={left}
          onLeaveQueue={leaveQueue}
          onConfirm={() => void confirm()}
        />
      )}
    </>
  );
}

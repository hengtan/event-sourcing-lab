import { ArrowUpDown } from "lucide-react";
import { useCallback, useMemo, useState, type FormEvent } from "react";
import type { AccountsApi, TransfersApi } from "../../lib/lab";
import { t } from "../../lib/i18n";
import { currencySymbol, formatMoney, isAccountId, parseAmount, toCents } from "../../lib/money";
import type { KnownAccount } from "../../lib/storage";
import { useStart } from "../../lib/useStart";
import { Button, ErrorState, Input, MoneyInput, Notice, PageGrid, PageHeader, Select, Skeleton, type SelectOption } from "../../ui";
import { maskOf, useAccountRows } from "../account/useAccounts";
import { rememberDraft } from "./draft";
import { ReviewSheet } from "./ReviewSheet";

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
}

const OTHER = "other";

export function TransferForm({ api, known, from: preset, onStarted }: Props) {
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

  const send = useCallback(
    (input: Input, key: string) => api.transfers.POST("/transfers", { params: { header: { "Idempotency-Key": key } }, body: input }),
    [api],
  );
  const { start, busy, error } = useStart(send);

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
    const started = await start({ fromAccountId: sourceId, toAccountId: targetId, amount });
    if (!started) return;
    rememberDraft(started.transferId, { fromAccountId: sourceId, toAccountId: targetId, amount, currency, startedAt: new Date().toISOString() });
    setReviewing(false);
    onStarted(started.transferId);
  }

  const after = (balance: number | undefined, sign: 1 | -1): number | undefined => (balance === undefined || amount === undefined ? undefined : (toCents(balance) + sign * toCents(amount)) / 100);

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
            <MoneyInput large label={t("transfer.amount")} currency={currencySymbol(currency)} placeholder={t("common.zeroAmount")} value={value} onChange={(e) => setValue(e.target.value)} hint={sourceRow?.balance === undefined ? undefined : t("transfer.available", { amount: formatMoney(sourceRow.balance, sourceRow.currency) })} />
            <div>
              <Button variant="primary" size="lg" type="submit">{t("transfer.review")}</Button>
            </div>
            {(problem ?? (reviewing ? undefined : error)) && <Notice tone="error">{problem ?? error}</Notice>}
          </form>
        )}
      </PageGrid>
      {amount !== undefined && isAccountId(sourceId) && isAccountId(targetId) && (
        <ReviewSheet
          open={reviewing}
          onOpenChange={setReviewing}
          amount={amount}
          currency={currency}
          from={{ id: sourceId, balanceAfter: after(sourceRow?.balance, -1) }}
          to={{ id: targetId, balanceAfter: after(targetRow?.balance, 1) }}
          busy={busy}
          error={error}
          onConfirm={() => void confirm()}
        />
      )}
    </>
  );
}

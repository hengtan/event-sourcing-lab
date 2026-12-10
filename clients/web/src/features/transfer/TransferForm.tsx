import { ArrowDown } from "lucide-react";
import { useCallback, useMemo, useState, type FormEvent } from "react";
import type { AccountsApi, TransfersApi } from "../../lib/lab";
import { t } from "../../lib/i18n";
import { currencySymbol, formatMoney, isAccountId, parseAmount } from "../../lib/money";
import type { KnownAccount } from "../../lib/storage";
import { useStart } from "../../lib/useStart";
import { Button, Card, Skeleton, CardBody, CardHeader, Description, Input, MoneyInput, Notice, PageGrid, PageHeader, Select, type SelectOption } from "../../ui";
import { maskOf, useAccountRows } from "../account/useAccounts";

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
  const { rows, loading } = useAccountRows(api, known);
  const own = useMemo(() => rows.filter((r) => r.own), [rows]);
  const hasOwn = own.length > 0;
  const [source, setSource] = useState(preset ?? "");
  const [target, setTarget] = useState("");
  const [other, setOther] = useState("");
  const [value, setValue] = useState("");
  const [problem, setProblem] = useState<string>();

  const sourceId = (hasOwn ? (source || own[0]?.id || "") : source).trim().toLowerCase();
  const targetChoice = hasOwn ? (target || own.find((r) => r.id !== sourceId)?.id || OTHER) : "";
  const targetId = (hasOwn ? (targetChoice === OTHER ? other : targetChoice) : target).trim().toLowerCase();
  const sourceRow = own.find((r) => r.id === sourceId);
  const currency = sourceRow?.currency;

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

  async function submit(event: FormEvent) {
    event.preventDefault();
    const amount = parseAmount(value);
    if (!isAccountId(sourceId) || !isAccountId(targetId)) return setProblem(t("transfer.needBoth"));
    if (sourceId === targetId) return setProblem(t("transfer.same"));
    if (amount === undefined) return setProblem(t("transfer.needAmount"));
    setProblem(undefined);
    const started = await start({ fromAccountId: sourceId, toAccountId: targetId, amount });
    if (started) onStarted(started.transferId);
  }

  const parsed = parseAmount(value);
  const summary = (
    <Card aria-label={t("transfer.summary")}>
      <CardHeader title={t("transfer.summary")} />
      <CardBody>
        <Description
          items={[
            { term: t("transfer.from"), value: sourceId && isAccountId(sourceId) ? maskOf(sourceId) : "-" },
            { term: t("transfer.to"), value: targetId && isAccountId(targetId) ? maskOf(targetId) : "-" },
            { term: t("transfer.amount"), value: parsed === undefined ? "-" : formatMoney(parsed, currency) },
            { term: t("transfer.fee"), value: t("transfer.noFee") },
            { term: t("transfer.arrival"), value: t("transfer.instant") },
          ]}
        />
        <p className="aside-note">{t("transfer.formLede")}</p>
      </CardBody>
    </Card>
  );

  return (
    <>
      <PageHeader title={t("transfer.formTitle")} />
      <PageGrid aside={summary}>
        <Card aria-label={t("transfer.formLabel")}>
          <CardBody>
            <form onSubmit={submit} noValidate className="form-stack">
              {loading ? (
                <>
                  <Skeleton height={40} />
                  <Skeleton height={40} />
                </>
              ) : hasOwn ? (
                <>
                  <Select label={t("transfer.fromLabel")} value={sourceId} onValueChange={setSource} options={fromOptions} />
                  <span className="form-arrow" aria-hidden="true"><ArrowDown size={16} /></span>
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
              <Button variant="primary" size="lg" block type="submit" loading={busy}>{busy ? t("common.sending") : t("transfer.submit")}</Button>
              {(problem ?? error) && <Notice tone="error">{problem ?? error}</Notice>}
            </form>
          </CardBody>
        </Card>
      </PageGrid>
    </>
  );
}

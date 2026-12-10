import { newIdempotencyKey } from "@lab/api-client";
import { ArrowLeftRight, Ellipsis, Plus, Wallet } from "lucide-react";
import { useState, type FormEvent } from "react";
import { tenantCurrency } from "../../lib/claims";
import { explain } from "../../lib/errors";
import { t } from "../../lib/i18n";
import type { AccountsApi } from "../../lib/lab";
import { isAccountId } from "../../lib/money";
import { customerId, type KnownAccount } from "../../lib/storage";
import { Amount, Badge, Button, Card, DropdownMenu, EmptyState, ErrorState, IconButton, Input, Notice, PageHeader, SkeletonRows, Skeleton, Sparkline, Table, type Column, type MenuAction } from "../../ui";
import { maskOf, totalsOf, useAccountRows, type AccountRow } from "./useAccounts";

interface Props {
  api: AccountsApi;
  known: readonly KnownAccount[];
  onOpen: (id: string) => void;
  onForget: (id: string) => void;
}

export function AccountPicker({ api, known, onOpen, onForget }: Props) {
  const [pasted, setPasted] = useState("");
  const [error, setError] = useState<string>();
  const [busy, setBusy] = useState(false);
  const { rows, loading, failed, retry } = useAccountRows(api, known, true);
  const totals = totalsOf(rows);
  const settled = rows.length > 0 && rows.every((r) => r.balance !== undefined);

  async function create() {
    setBusy(true);
    setError(undefined);
    try {
      const result = await api.accounts.POST("/accounts", {
        params: { header: { "Idempotency-Key": newIdempotencyKey() } },
        body: { holderId: customerId(), currency: tenantCurrency() },
      });
      if (result.data) onOpen(result.data.accountId);
      else setError(explain(result.error));
    } catch (e) {
      setError(explain(e));
    } finally {
      setBusy(false);
    }
  }

  function paste(event: FormEvent) {
    event.preventDefault();
    if (!isAccountId(pasted)) {
      setError(t("picker.invalidId"));
      return;
    }
    onOpen(pasted.trim().toLowerCase());
  }

  const columns: Column<AccountRow>[] = [
    {
      key: "name",
      header: t("picker.colAccount"),
      cell: (r) => (
        <button className="acct-name" type="button" onClick={() => onOpen(r.id)}>
          <span className="acct-icon" aria-hidden="true"><Wallet size={16} /></span>
          <span className="acct-text">
            <span className="acct-title">{t("picker.current")}</span>
            <span className="acct-mask mono">{maskOf(r.id)}</span>
          </span>
        </button>
      ),
    },
    { key: "currency", header: t("picker.colCurrency"), hideOnSmall: true, cell: (r) => (r.currency ? <Badge>{r.currency}</Badge> : <Skeleton width={36} height={18} />) },
    { key: "trend", header: t("picker.colTrend"), hideOnSmall: true, cell: (r) => (r.trend ? <Sparkline values={r.trend} /> : <Skeleton width={96} height={24} />) },
    {
      key: "balance",
      header: t("picker.colBalance"),
      align: "end",
      cell: (r) => (r.balance === undefined ? <Skeleton width={88} height={16} className="skeleton-end" /> : <Amount value={r.balance} currency={r.currency} size="md" />),
    },
    {
      key: "actions",
      header: t("picker.colActions"),
      srOnlyHeader: true,
      align: "end",
      cell: (r) => {
        const actions: MenuAction[] = [
          { key: "open", label: t("common.open"), icon: Wallet, onSelect: () => onOpen(r.id) },
          { key: "transfer", label: t("picker.transfer"), icon: ArrowLeftRight, onSelect: () => (window.location.hash = `/transfers?from=${r.id}`) },
          { key: "deposit", label: t("picker.deposit"), icon: Plus, onSelect: () => onOpen(r.id) },
        ];
        if (!r.own) actions.push({ key: "forget", label: t("picker.cardForget", { id: r.id }), onSelect: () => onForget(r.id), danger: true });
        return (
          <div className="row-actions">
            <Button variant="ghost" size="sm" icon={ArrowLeftRight} onClick={() => (window.location.hash = `/transfers?from=${r.id}`)}>{t("picker.transfer")}</Button>
            <Button variant="ghost" size="sm" icon={Plus} onClick={() => onOpen(r.id)}>{t("picker.deposit")}</Button>
            <DropdownMenu trigger={<IconButton icon={Ellipsis} label={t("picker.more", { mask: maskOf(r.id) })} size="sm" />} actions={actions} />
          </div>
        );
      },
    },
  ];

  const openAction = (
    <Button variant="ghost" icon={Plus} loading={busy} onClick={() => void create()} className="table-add">
      {busy ? t("picker.opening") : t("picker.openButton")}
    </Button>
  );

  return (
    <>
      <PageHeader title={t("picker.title")} description={t("picker.lede")} />

      {rows.length > 0 && (
        <section className="total" aria-label={t("picker.totalLabel")}>
          <span className="total-label">{t("picker.totalLabel")}</span>
          {settled && totals.length > 0 ? (
            <div className="total-figures">
              {totals.map((x) => (
                <Amount key={x.currency} value={x.cents / 100} currency={x.currency} size="display" tick />
              ))}
            </div>
          ) : (
            <Skeleton width={260} height={46} />
          )}
          <span className="total-sub">{t(rows.length === 1 ? "picker.acrossOne" : "picker.acrossMany", { count: rows.length })}</span>
        </section>
      )}

      <Card flush aria-label={t("picker.listLabel")}>
        {failed && rows.length === 0 ? (
          <ErrorState onRetry={retry} />
        ) : loading && rows.length === 0 ? (
          <SkeletonRows rows={2} label={t("common.loading")} />
        ) : rows.length > 0 ? (
          <Table rows={rows} columns={columns} rowKey={(r) => r.id} label={t("picker.listLabel")} footer={openAction} />
        ) : (
          <EmptyState icon={Wallet} title={t("picker.emptyTitle")} action={<Button variant="primary" size="lg" loading={busy} onClick={() => void create()}>{busy ? t("picker.opening") : t("picker.openButton")}</Button>}>
            {t("picker.startLede")}
          </EmptyState>
        )}
      </Card>

      <details className="by-id">
        <summary>{t("picker.byId")}</summary>
        <form onSubmit={paste} className="by-id-form" noValidate>
          <Input label={t("picker.pasteLabel")} placeholder={t("picker.pastePlaceholder")} value={pasted} onChange={(e) => setPasted(e.target.value)} />
          <Button type="submit">{t("common.open")}</Button>
        </form>
      </details>
      {error && <Notice tone="error">{error}</Notice>}
    </>
  );
}


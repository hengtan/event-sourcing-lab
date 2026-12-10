import { newIdempotencyKey } from "@lab/api-client";
import { useCallback, useEffect, useState, type FormEvent } from "react";
import { tenantCurrency } from "../../lib/claims";
import { dictionary, getLocale, t, type Key } from "../../lib/i18n";
import { explain, messageFor } from "../../lib/errors";
import type { LedgerApi } from "../../lib/lab";
import { Inbox, Scale } from "lucide-react";
import { Badge, Button, Card, CardBody, CardHeader, EmptyState, Notice, PageGrid, PageHeader, Segmented, Skeleton, StatStrip, Textarea, type Tone } from "../../ui";
import { deadline, filters, span, type OpsItem, type OpsStatus } from "./model";

interface Summary {
  open: number;
  inProgress: number;
  overdue: number;
  resolved: number;
  resolvedInTime: number;
}

const filterLabel = (f: OpsStatus | "All"): string => (f === "All" ? t("ops.all") : f === "Open" ? t("ops.open") : f === "InProgress" ? t("ops.inProgress") : t("ops.action.resolved"));

const timeText = (ms: number): string => {
  const { unit, n } = span(ms);
  return t(unit === "hours" ? "ops.hours" : "ops.minutes", { n });
};

const labelOf = (prefix: string, name: string): string => {
  const key = `${prefix}${name}` as Key;
  return key in dictionary[getLocale()] ? t(key) : name;
};

export function OperationsScreen({ api, staff, me }: { api: LedgerApi; staff: boolean; me: string }) {
  const [filter, setFilter] = useState<OpsStatus | "All">("All");
  const [items, setItems] = useState<OpsItem[]>();
  const [summary, setSummary] = useState<Summary>();
  const [message, setMessage] = useState<{ tone: "ok" | "error"; text: string }>();
  const [busy, setBusy] = useState<string>();
  const [resolving, setResolving] = useState<string>();
  const [resolution, setResolution] = useState("");
  const [now, setNow] = useState(() => Date.now());

  const load = useCallback(async () => {
    try {
      const [list, sum] = await Promise.all([
        api.ledger.GET("/ops/items", { params: { query: filter === "All" ? {} : { status: filter }, header: {} } }),
        api.ledger.GET("/ops/summary", { params: { header: {} } }),
      ]);
      if (list.data) setItems(list.data as OpsItem[]);
      else setMessage({ tone: "error", text: messageFor(list.error) });
      if (sum.data) setSummary(sum.data);
      setNow(Date.now());
    } catch (e) {
      setMessage({ tone: "error", text: explain(e) });
    }
  }, [api, filter]);

  useEffect(() => {
    if (staff) void load();
  }, [staff, load]);

  if (!staff) {
    return (
      <>
        <PageHeader title={t("ops.title")} />
        <Notice tone="info">{t("ops.staffOnly")}</Notice>
      </>
    );
  }

  async function compare() {
    setBusy("compare");
    setMessage(undefined);
    try {
      const result = await api.ledger.POST("/ops/reconciliations", { params: { header: { "Idempotency-Key": newIdempotencyKey() } }, body: { currency: tenantCurrency() } });
      if (result.data) {
        const r = result.data;
        setMessage({
          tone: "ok",
          text: r.divergences.length === 0 && r.opened === 0 && r.autoResolved === 0
            ? t("ops.ranClean", { bank: r.bankLines, book: r.bookLines })
            : t("ops.ran", { bank: r.bankLines, book: r.bookLines, opened: r.opened, healed: r.autoResolved }),
        });
        await load();
      } else setMessage({ tone: "error", text: messageFor(result.error) });
    } catch (e) {
      setMessage({ tone: "error", text: explain(e) });
    } finally {
      setBusy(undefined);
    }
  }

  async function take(item: OpsItem) {
    setBusy(item.id);
    setMessage(undefined);
    try {
      const result = await api.ledger.POST("/ops/items/{id}/assign", { params: { path: { id: item.id }, header: { "Idempotency-Key": newIdempotencyKey() } }, body: { owner: me } });
      if (!result.data) setMessage({ tone: "error", text: messageFor(result.error) });
      await load();
    } catch (e) {
      setMessage({ tone: "error", text: explain(e) });
    } finally {
      setBusy(undefined);
    }
  }

  async function close(event: FormEvent, item: OpsItem) {
    event.preventDefault();
    setBusy(item.id);
    setMessage(undefined);
    try {
      const result = await api.ledger.POST("/ops/items/{id}/resolve", { params: { path: { id: item.id }, header: { "Idempotency-Key": newIdempotencyKey() } }, body: { resolution } });
      if (result.data) {
        setResolving(undefined);
        setResolution("");
      } else setMessage({ tone: "error", text: messageFor(result.error) });
      await load();
    } catch (e) {
      setMessage({ tone: "error", text: explain(e) });
    } finally {
      setBusy(undefined);
    }
  }

  const stats = summary
    ? [
        { label: t("ops.open"), value: summary.open },
        { label: t("ops.inProgress"), value: summary.inProgress },
        { label: t("ops.overdue"), value: summary.overdue, alert: summary.overdue > 0 },
        { label: t("ops.closedInTime"), value: summary.resolvedInTime },
      ]
    : undefined;

  const aside = (
    <Card aria-label={t("ops.compare")}>
      <CardHeader title={t("ops.compare")} description={t("ops.compareNote")} />
      <CardBody>
        <Button variant="primary" icon={Scale} loading={busy === "compare"} onClick={() => void compare()}>{busy === "compare" ? t("ops.comparing") : t("ops.compare")}</Button>
        {message && <Notice tone={message.tone === "ok" ? "ok" : "error"}>{message.text}</Notice>}
      </CardBody>
    </Card>
  );

  const toneOf = (tone: string): Tone => (tone === "late" ? "err" : tone === "closed" ? "ok" : tone === "closedLate" ? "warn" : "neutral");

  return (
    <>
      <PageHeader title={t("ops.title")} description={t("ops.lede")} />
      {stats ? <StatStrip items={stats} label={t("ops.summary")} /> : <Skeleton height={76} />}
      <div className="ops-gap" />
      <PageGrid aside={aside}>
        <Card flush aria-label={t("ops.itemsLabel")}>
          <div className="ops-toolbar">
            <Segmented label={t("ops.filter")} options={filters.map((f) => ({ value: f, label: filterLabel(f) }))} value={filter} onChange={setFilter} />
          </div>
          {items?.length === 0 && <EmptyState icon={Inbox} title={t("ops.emptyTitle")}>{t("ops.empty")}</EmptyState>}
          <ul className="ops-list" aria-label={t("ops.itemsLabel")}>
            {items?.map((item) => {
              const d = deadline(item, now);
              return (
                <li key={item.id} className="ops-item" data-tone={d.tone}>
                  <div className="ops-head">
                    <strong>{labelOf("ops.kind.", item.kind)}</strong>
                    <Badge tone={toneOf(d.tone)} dot>
                      {d.tone === "ok" ? t("ops.dueIn", { time: timeText(d.ms) }) : d.tone === "late" ? t("ops.overdueBy", { time: timeText(d.ms) }) : d.tone === "closed" ? t("ops.closedOnTime") : t("ops.closedLate")}
                    </Badge>
                  </div>
                  <p className="ops-subject">{item.subject}</p>
                  <p className="muted">{item.owner ? t("ops.owner", { owner: item.owner }) : t("ops.noOwner")}</p>
                  {item.resolution && <p className="muted">{t("ops.resolution", { text: item.resolution })}</p>}
                  <details className="ops-details">
                    <summary>{t("ops.technical")}</summary>
                    <p className="muted">{item.detail}</p>
                    <ol className="ops-history" aria-label={t("ops.history")}>
                      {item.history.map((h, i) => (
                        <li key={i}>{labelOf("ops.action.", h.action)} · {h.actor} · {new Date(h.at).toLocaleString(getLocale())}</li>
                      ))}
                    </ol>
                  </details>
                  {item.status !== "Resolved" && resolving !== item.id && (
                    <div className="form-actions">
                      {!item.owner && <Button variant="primary" size="sm" loading={busy === item.id} onClick={() => void take(item)}>{busy === item.id ? t("ops.taking") : t("ops.take")}</Button>}
                      {item.owner && <Button size="sm" onClick={() => { setResolving(item.id); setResolution(""); }}>{t("ops.resolve")}</Button>}
                    </div>
                  )}
                  {resolving === item.id && (
                    <form onSubmit={(e) => void close(e, item)} noValidate className="form-stack">
                      <Textarea label={t("ops.resolveWhat")} rows={3} value={resolution} onChange={(e) => setResolution(e.target.value)} />
                      <div className="form-actions">
                        <Button variant="primary" size="sm" type="submit" loading={busy === item.id}>{t("ops.resolveConfirm")}</Button>
                        <Button variant="ghost" size="sm" onClick={() => setResolving(undefined)}>{t("common.cancel")}</Button>
                      </div>
                    </form>
                  )}
                </li>
              );
            })}
          </ul>
        </Card>
      </PageGrid>
    </>
  );
}

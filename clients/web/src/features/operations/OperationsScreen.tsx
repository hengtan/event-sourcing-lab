import { newIdempotencyKey } from "@lab/api-client";
import { useCallback, useEffect, useState, type FormEvent } from "react";
import { tenantCurrency } from "../../lib/claims";
import { dictionary, getLocale, t, type Key } from "../../lib/i18n";
import { explain, messageFor } from "../../lib/errors";
import type { LedgerApi } from "../../lib/lab";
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
        <p className="eyebrow">{t("ops.eyebrow")}</p>
        <h1>{t("ops.title")}</h1>
        <p className="note" role="status">{t("ops.staffOnly")}</p>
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

  const tiles: readonly [string, number, boolean?][] = summary
    ? [[t("ops.open"), summary.open], [t("ops.inProgress"), summary.inProgress], [t("ops.overdue"), summary.overdue, summary.overdue > 0], [t("ops.closedInTime"), summary.resolvedInTime]]
    : [];

  return (
    <>
      <p className="eyebrow">{t("ops.eyebrow")}</p>
      <h1>{t("ops.title")}</h1>
      <p className="lede">{t("ops.lede")}</p>

      {summary && (
        <section className="tiles" aria-label={t("ops.summary")}>
          {tiles.map(([label, value, alert]) => (
            <div key={label} className="tile" data-alert={alert ? "true" : undefined}>
              <span className="tile-value">{value}</span>
              <span className="tile-label">{label}</span>
            </div>
          ))}
        </section>
      )}

      <section className="card" aria-label={t("ops.compare")}>
        <button className="pill" type="button" disabled={busy === "compare"} onClick={() => void compare()}>{busy === "compare" ? t("ops.comparing") : t("ops.compare")}</button>
        <p className="note">{t("ops.compareNote")}</p>
        {message && <p className={message.tone === "ok" ? "note" : "error"} role={message.tone === "ok" ? "status" : "alert"}>{message.text}</p>}
      </section>

      <section className="card" aria-label={t("ops.itemsLabel")}>
        <div className="seg" role="group" aria-label={t("ops.filter")}>
          {filters.map((f) => (
            <button key={f} type="button" aria-pressed={filter === f} onClick={() => setFilter(f)}>{filterLabel(f)}</button>
          ))}
        </div>
        {items?.length === 0 && <p className="note">{t("ops.empty")}</p>}
        <ul className="ops-list" aria-label={t("ops.itemsLabel")}>
          {items?.map((item) => {
            const d = deadline(item, now);
            return (
              <li key={item.id} className="ops-item" data-tone={d.tone}>
                <div className="ops-head">
                  <strong>{labelOf("ops.kind.", item.kind)}</strong>
                  <span className="chip" data-tone={d.tone}>
                    {d.tone === "ok" ? t("ops.dueIn", { time: timeText(d.ms) }) : d.tone === "late" ? t("ops.overdueBy", { time: timeText(d.ms) }) : d.tone === "closed" ? t("ops.closedOnTime") : t("ops.closedLate")}
                  </span>
                </div>
                <p className="ops-subject">{item.subject}</p>
                <p className="note">{item.owner ? t("ops.owner", { owner: item.owner }) : t("ops.noOwner")}</p>
                {item.resolution && <p className="note">{t("ops.resolution", { text: item.resolution })}</p>}
                <details>
                  <summary>{t("ops.technical")}</summary>
                  <p className="note">{item.detail}</p>
                  <ol className="ops-history" aria-label={t("ops.history")}>
                    {item.history.map((h, i) => (
                      <li key={i}>{labelOf("ops.action.", h.action)} · {h.actor} · {new Date(h.at).toLocaleString(getLocale())}</li>
                    ))}
                  </ol>
                </details>
                {item.status !== "Resolved" && resolving !== item.id && (
                  <div className="row">
                    {!item.owner && <button className="pill" type="button" disabled={busy === item.id} onClick={() => void take(item)}>{busy === item.id ? t("ops.taking") : t("ops.take")}</button>}
                    {item.owner && <button className="ghost" type="button" onClick={() => { setResolving(item.id); setResolution(""); }}>{t("ops.resolve")}</button>}
                  </div>
                )}
                {resolving === item.id && (
                  <form onSubmit={(e) => void close(e, item)} noValidate>
                    <label className="stack">
                      <span>{t("ops.resolveWhat")}</span>
                      <textarea className="field" rows={3} value={resolution} onChange={(e) => setResolution(e.target.value)} />
                    </label>
                    <div className="row">
                      <button className="pill" type="submit" disabled={busy === item.id}>{t("ops.resolveConfirm")}</button>
                      <button className="ghost" type="button" onClick={() => setResolving(undefined)}>{t("common.cancel")}</button>
                    </div>
                  </form>
                )}
              </li>
            );
          })}
        </ul>
      </section>
    </>
  );
}

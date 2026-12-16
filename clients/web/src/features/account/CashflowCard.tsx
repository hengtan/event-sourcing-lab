import { ChevronLeft, ChevronRight } from "lucide-react";
import { useEffect, useMemo, useRef, useState } from "react";
import { t } from "../../lib/i18n";
import { fromCents, localeFor, toCents } from "../../lib/money";
import { Amount, Button, IconButton, Money, Segmented, Skeleton } from "../../ui";
import { aggregateCashflow, dayText, daysBetween, defaultIndex, netState, totalsOf, type Period } from "./cashflow";
import { CashflowChart, Glyph, Legend, NetMark, liveText, stateText } from "./CashflowChart";
import { InlineNotice } from "./InlineNotice";
import type { Line } from "./model";
import { useToday } from "./useToday";

interface Props {
  lines: readonly Line[];
  currency: string;
  balance: number;
  ownAccountIds: ReadonlySet<string> | undefined;
  ownFailed?: boolean;
  onRetryOwn?: () => void;
  onShowLedger?: () => void;
  onAddMoney?: () => void;
  now?: Date;
}

const NO_OWN: ReadonlySet<string> = new Set();

export function CashflowSkeleton({ announce = true }: { announce?: boolean }) {
  return (
    <div className="cf cf-skeleton" data-testid="cashflow-skeleton" aria-busy="true">
      {announce && <span className="sr" role="status">{t("cash.loading")}</span>}
      <div className="cf-head">
        <Skeleton width={190} height={20} />
      </div>
      <div className="cf-kpis" aria-hidden="true">
        {[0, 1, 2].map((i) => (
          <div key={i} className="cf-kpi" data-kind={i === 2 ? "net" : undefined}>
            <span className="cf-kpi-label"><Skeleton width={i === 2 ? 120 : 84} height={16} /></span>
            <Skeleton width={i === 2 ? 132 : 150} height={32} className="cf-kpi-fig-skel" />
          </div>
        ))}
      </div>
      <div className="cf-toolbar" aria-hidden="true">
        <Skeleton width={128} height={40} className="skeleton-pill cf-seg-skel" />
        <span className="cf-pager"><Skeleton width={44} height={44} className="skeleton-round" /><Skeleton width={44} height={44} className="skeleton-round" /></span>
      </div>
      <div className="cf-skeleton-plot" aria-hidden="true">
        <Skeleton className="cf-skeleton-block" />
        <span className="cf-skeleton-axis">{Array.from({ length: 7 }, (_, i) => <Skeleton key={i} width={22} height={10} />)}</span>
      </div>
    </div>
  );
}

function Announcer({ text }: { text: string }) {
  const [said, setSaid] = useState("");
  useEffect(() => {
    const id = window.setTimeout(() => setSaid(text), 150);
    return () => window.clearTimeout(id);
  }, [text]);
  return (
    <span className="sr" role="status" data-testid="cashflow-updating-live">
      {said}
    </span>
  );
}

function SelectionAnnouncer({ text, scope }: { text: string; scope: string }) {
  const [said, setSaid] = useState("");
  const previous = useRef<{ text: string; scope: string }>({ text, scope });
  useEffect(() => {
    const before = previous.current;
    previous.current = { text, scope };
    if (before.scope !== scope || before.text === text) return;
    if (document.activeElement?.getAttribute("role") === "slider") return;
    const id = window.setTimeout(() => setSaid(text), 150);
    return () => window.clearTimeout(id);
  }, [text, scope]);
  return (
    <span className="sr" role="status" aria-live="polite" aria-atomic="true" data-testid="cashflow-selection-live">
      {said}
    </span>
  );
}

export function CashflowCard({ lines, currency, balance, ownAccountIds, ownFailed = false, onRetryOwn, onShowLedger, onAddMoney, now }: Props) {
  const [period, setPeriod] = useState<Period>("week");
  const [picked, setPicked] = useState<Record<Period, string | undefined>>({ week: undefined, month: undefined });
  const locale = localeFor(currency);
  const today = useToday();
  const flow = useMemo(() => aggregateCashflow(lines, ownAccountIds ?? NO_OWN, now), [lines, ownAccountIds, now, today]);
  const buckets = period === "week" ? flow.weeks : flow.months;
  const provisional = ownAccountIds === undefined && !ownFailed;

  if (flow.empty) {
    return (
      <div className="chart-empty" data-testid="cashflow-empty">
        <strong>{t("cash.emptyTitle")}</strong>
        <span>{flow.reconciliation.openingCount > 0 ? t("cash.emptyOpening") : t("cash.emptyBody")}</span>
        {onAddMoney && (
          <Button variant="secondary" size="sm" onClick={onAddMoney} className="chart-empty-action">
            {t("cash.emptyAction")}
          </Button>
        )}
      </div>
    );
  }

  const found = buckets.findIndex((b) => b.key === picked[period]);
  const selected = found >= 0 ? found : defaultIndex(buckets);
  const select = (index: number) => setPicked((prev) => ({ ...prev, [period]: buckets[index]?.key }));
  const totals = totalsOf(buckets);
  const first = buckets[0]!;
  const lastBucket = buckets[buckets.length - 1]!;
  const rec = flow.reconciliation;
  const matches = rec.balanceCents === toCents(balance);
  const prevLabel = t(period === "week" ? "cash.prevWeek" : "cash.prevMonth");
  const nextLabel = t(period === "week" ? "cash.nextWeek" : "cash.nextMonth");
  const fromMs = Math.max(first.startMs, flow.firstMs ?? first.startMs);
  const nowMs = (now ?? new Date()).getTime();
  const toMs = Math.min(lastBucket.endMs, Math.max(nowMs, lastBucket.startMs));
  const from = dayText(fromMs, locale);
  const to = dayText(toMs, locale);
  const span = daysBetween(fromMs, toMs) + 1;
  const netLabel = span === 1 ? t("cash.netOverOne") : t("cash.netOver", { count: span });
  const netKind = netState(totals.netCents);
  const quiet = flow.quiet[period];
  const openingDetail = [rec.openingReference, rec.openingMs === undefined ? undefined : dayText(rec.openingMs, locale)].filter(Boolean).join(", ");

  const toolbar = (
    <div className="cf-toolbar">
      <Segmented
        label={t("cash.period")}
        options={[
          { value: "week", label: t("cash.week") },
          { value: "month", label: t("cash.month") },
        ]}
        value={period}
        onChange={setPeriod}
        className="cf-period"
      />
      {!quiet && (
        <div className="cf-pager">
          <IconButton icon={ChevronLeft} label={prevLabel} aria-disabled={selected === 0 || undefined} onClick={() => selected > 0 && select(selected - 1)} data-testid="cashflow-prev" />
          <IconButton icon={ChevronRight} label={nextLabel} aria-disabled={selected === buckets.length - 1 || undefined} onClick={() => selected < buckets.length - 1 && select(selected + 1)} data-testid="cashflow-next" />
        </div>
      )}
    </div>
  );

  return (
    <div className="cf" data-testid="cashflow" data-provisional={provisional ? "true" : undefined}>
      <div className="cf-head">
        <p className="cf-window" data-testid="cashflow-window">{t("cash.window", { from, to })}</p>
        {provisional && (
          <span className="cf-updating" aria-hidden="true" data-testid="cashflow-updating">
            {t("cash.updating")}
          </span>
        )}
        <Announcer text={provisional ? `${t("cash.updating")}. ${t("cash.updatingNote")}` : ""} />
      </div>

      {ownFailed && (
        <InlineNotice tone="warn" onRetry={onRetryOwn} testId="cashflow-own-failed">
          {t("cash.unknownOwn")}
        </InlineNotice>
      )}

      {quiet ? (
        <>
          {toolbar}
          <div className="chart-empty" data-testid="cashflow-quiet">
            <strong>{t("cash.quietTitle")}</strong>
            <span>{t("cash.quietBody")}</span>
            {onShowLedger && (
              <Button variant="secondary" size="sm" onClick={onShowLedger} className="chart-empty-action">
                {t("cash.quietAction")}
              </Button>
            )}
          </div>
        </>
      ) : (
        <>
          <div className="cf-kpis" data-testid="cashflow-kpis">
            <div className="cf-kpi" data-kind="in">
              <span className="cf-kpi-label">
                <Glyph kind="in" />
                {t("statement.in")}
              </span>
              <Amount value={fromCents(totals.inCents)} currency={currency} size="display" tone="in" className="cf-kpi-fig" testId="cashflow-in" />
            </div>
            <div className="cf-kpi" data-kind="out">
              <span className="cf-kpi-label">
                <Glyph kind="out" />
                {t("statement.out")}
              </span>
              <Amount value={fromCents(totals.outCents)} currency={currency} size="display" tone="out" className="cf-kpi-fig" testId="cashflow-out" />
            </div>
            <div className="cf-kpi" data-kind="net">
              <span className="cf-kpi-label">
                {netLabel}
                <span className="cf-state" data-state={netKind} data-testid="cashflow-state">
                  <NetMark state={netKind} />
                  {stateText(totals.netCents)}
                </span>
              </span>
              <Amount value={fromCents(totals.netCents)} currency={currency} size="display" tone="neutral" signed className="cf-kpi-fig" testId="cashflow-net" />
            </div>
          </div>

          {toolbar}
          <SelectionAnnouncer text={liveText(buckets[selected]!, currency, locale)} scope={`${period}:${buckets.length}`} />
          <CashflowChart buckets={buckets} currency={currency} period={period} selected={selected} onSelect={select} />
          <Legend />
        </>
      )}

      <p className="cf-help" data-testid="cashflow-help">
        {t("cash.help")} {t("cash.partialNote")}
      </p>

      <details className="cf-rec" data-testid="cashflow-rec">
        <summary>
          <ChevronRight size={16} className="cf-rec-chev" aria-hidden="true" />
          {t("cash.recTitle")}
        </summary>
        <div className="cf-rec-body">
          <p className="cf-rec-lead" data-testid="cashflow-rec-lead">{t("cash.recLead")}</p>
          <p>{t("cash.recIntro")}</p>
          {rec.firstMs !== undefined && rec.lastMs !== undefined && <p data-testid="cashflow-rec-window">{t("cash.recWindow", { from: dayText(rec.firstMs, locale), to: dayText(rec.lastMs, locale) })}</p>}
          <dl className="cf-rec-list">
            <div>
              <dt>{t("statement.in")}</dt>
              <dd><Money value={fromCents(rec.inCents)} currency={currency} signed /></dd>
            </div>
            <div>
              <dt>{t("statement.out")}</dt>
              <dd><Money value={fromCents(-rec.outCents)} currency={currency} signed /></dd>
            </div>
            <div>
              <dt>{t("cash.recInternal")}</dt>
              <dd><Money value={fromCents(rec.internalCents)} currency={currency} signed /></dd>
            </div>
            {rec.openingCount > 0 && (
              <div>
                <dt>
                {t("cash.recOpening")}
                {openingDetail && <small className="cf-rec-note" data-testid="cashflow-rec-opening-line">{openingDetail}</small>}
              </dt>
                <dd><Money value={fromCents(rec.openingCents)} currency={currency} signed /></dd>
              </div>
            )}
            {rec.reversedCount > 0 && (
              <div>
                <dt>{t("cash.recReversed")}</dt>
                <dd><Money value={fromCents(rec.reversedCents)} currency={currency} signed /></dd>
              </div>
            )}
            <div className="cf-rec-total">
              <dt>{t("cash.recBalance")}</dt>
              <dd><Money value={fromCents(rec.balanceCents)} currency={currency} /></dd>
            </div>
          </dl>
          {flow.undated > 0 && <p data-testid="cashflow-rec-undated">{flow.undated === 1 ? t("cash.recUndatedOne") : t("cash.recUndated", { count: flow.undated })}</p>}
          <p className="cf-rec-state" data-ok={matches ? "true" : "false"} data-testid="cashflow-rec-state">
            {matches ? t("cash.recOk") : t("cash.recOff")}
          </p>
        </div>
      </details>
    </div>
  );
}

import { useEffect, useId, useMemo, useRef, useState, type CSSProperties, type KeyboardEvent, type PointerEvent, type ReactNode } from "react";
import { t } from "../../lib/i18n";
import { compactMoneyParts, formatMoney, fromCents, localeFor } from "../../lib/money";
import { Amount, CompactMoney } from "../../ui";
import { useWidth } from "./BalanceChart";
import { dayOnly, dayText, monthOnly, netState, periodTitle, type Bucket, type NetState, type Period } from "./cashflow";
import { niceTicks, planAxis, separateMarkers } from "./cashflowGeometry";

interface Props {
  buckets: readonly Bucket[];
  currency: string;
  period: Period;
  selected: number;
  onSelect: (index: number) => void;
}

export const COMPACT_BELOW = 560;
const BUBBLE_GAP = 12;
export const ROW_LAYOUT_FROM = 820;
const TRI = 6.5;
const TRI_SELECTED = 7.5;
const TOUCH_SLOP = 8;
const SELECTED_LABEL_GAP = 18;
const TRI_FILL = 0.55;
const TRI_FLOOR = 3;

const CHAR = 6.9;
const SYMBOL_CHAR = 6.4;

const compactWidth = (cents: number, currency: string, signed: boolean): number =>
  compactMoneyParts(Math.abs(cents) / 100, currency).reduce((sum, p) => sum + p.text.length * (p.kind === "currency" ? SYMBOL_CHAR : CHAR), signed && cents !== 0 ? CHAR + 2 : 0);

const signedText = (cents: number, currency: string): string => (cents === 0 ? formatMoney(0, currency) : `${cents < 0 ? "−" : "+"}${formatMoney(Math.abs(fromCents(cents)), currency)}`);

const STATE_KEY = { surplus: "cash.surplus", even: "cash.even", shortfall: "cash.shortfall" } as const;

export const stateText = (cents: number): string => t(STATE_KEY[netState(cents)]);

export function liveText(bucket: Bucket, currency: string, locale: string): string {
  return t("cash.live", {
    title: periodTitle(bucket, locale),
    partial: bucket.partial ? `, ${t("cash.partial")}` : "",
    in: formatMoney(fromCents(bucket.inCents), currency),
    out: formatMoney(fromCents(bucket.outCents), currency),
    net: signedText(bucket.netCents, currency),
    state: stateText(bucket.netCents).toLocaleLowerCase(locale),
  });
}

export function Glyph({ kind, width = 26 }: { kind: "in" | "out"; width?: number }) {
  const h = 12;
  const c = h / 2;
  return (
    <svg className="cf-glyph" width={width} height={h} viewBox={`0 0 ${width} ${h}`} aria-hidden="true" focusable="false">
      {kind === "in" ? (
        <>
          <line x1="1" y1={c} x2={width - 1} y2={c} className="cf-stroke-in" strokeWidth="2.5" strokeLinecap="round" />
          <circle cx={width / 2} cy={c} r="3.6" className="cf-mark cf-mark-in" strokeWidth="2" />
        </>
      ) : (
        <>
          <line x1="1" y1={c} x2={width - 1} y2={c} className="cf-stroke-out" strokeWidth="2.25" strokeDasharray="5 3.5" />
          <rect x={width / 2 - 3.4} y={c - 3.4} width="6.8" height="6.8" transform={`rotate(45 ${width / 2} ${c})`} className="cf-mark cf-mark-out" strokeWidth="2" />
        </>
      )}
    </svg>
  );
}

export function NetMark({ state, size = 10, hollow = false }: { state: NetState; size?: number; hollow?: boolean }) {
  const r = size / 2 - 0.6;
  const c = size / 2;
  const up = state === "surplus";
  const points = up ? `${c},${c - r} ${c + r},${c + r * 0.8} ${c - r},${c + r * 0.8}` : `${c},${c + r} ${c + r},${c - r * 0.8} ${c - r},${c - r * 0.8}`;
  return (
    <svg className="cf-tri" width={size} height={size} viewBox={`0 0 ${size} ${size}`} aria-hidden="true" focusable="false" data-tone={state}>
      {state === "even" ? <rect x={0.6} y={c - 1.75} width={size - 1.2} height={3.5} rx={1.75} className={hollow ? "cf-tri-hollow" : "cf-tri-solid"} /> : <polygon points={points} className={hollow ? "cf-tri-hollow" : "cf-tri-solid"} strokeLinejoin="round" />}
    </svg>
  );
}

function path(points: readonly (readonly [number, number])[]): string {
  return points.map(([x, y], i) => `${i === 0 ? "M" : "L"}${x.toFixed(2)} ${y.toFixed(2)}`).join(" ");
}

function lineParts(points: readonly (readonly [number, number])[], buckets: readonly Bucket[]): { solid: string[]; dotted: string[] } {
  const solid: string[] = [];
  const dotted: string[] = [];
  let run: (readonly [number, number])[] = [];
  const flush = () => {
    if (run.length > 1) solid.push(path(run));
    run = [];
  };
  for (let i = 0; i < points.length - 1; i++) {
    if (buckets[i]!.ongoing || buckets[i + 1]!.ongoing) {
      flush();
      dotted.push(path([points[i]!, points[i + 1]!]));
    } else {
      if (run.length === 0) run.push(points[i]!);
      run.push(points[i + 1]!);
    }
  }
  flush();
  return { solid, dotted };
}

export function CashflowChart({ buckets, currency, period, selected, onSelect }: Props) {
  const [ref, width] = useWidth();
  const bubbleRef = useRef<HTMLDivElement>(null);
  const hintId = useId();
  const rowLayout = width >= ROW_LAYOUT_FROM;
  const [measured, setMeasured] = useState<{ w: number; h: number; row: boolean }>();
  const bubbleSize = measured && measured.row === rowLayout ? measured : rowLayout ? { w: 740, h: 42 } : { w: 340, h: 100 };
  const plotTop = bubbleSize.h + BUBBLE_GAP;
  const locale = localeFor(currency);
  const total = buckets.length;
  const compact = width < COMPACT_BELOW;
  const sel = Math.min(Math.max(selected, 0), total - 1);
  const current = buckets[sel]!;
  const last = total - 1;

  const geo = useMemo(() => {
    const maxCents = Math.max(0, ...buckets.map((b) => Math.max(b.inCents, b.outCents)));
    const ticks = niceTicks(maxCents);
    const ymax = ticks[ticks.length - 1]!;
    const longest = Math.max(...ticks.map((v) => compactWidth(v, currency, false)));
    const left = Math.max(36, Math.ceil(longest) + 16);
    const right = compact ? 14 : 104;
    const plotW = Math.max(80, width - left - right);
    const band = plotW / total;
    const plotH = compact ? 190 : 300;
    const y0 = plotTop + plotH;
    const x = (i: number) => left + (i + 0.5) * band;
    const y = (cents: number) => y0 - (cents / ymax) * plotH;
    const inYs: number[] = [];
    const outYs: number[] = [];
    buckets.forEach((b) => {
      const sep = separateMarkers(b.inCents, b.outCents, y(b.inCents), y(b.outCents));
      inYs.push(sep.inY);
      outYs.push(sep.outY);
    });
    const xs = buckets.map((_, i) => x(i));
    const stripY = y0 + (compact ? 64 : 48);
    const height = stripY + (compact ? 16 : 34);
    return { ticks, left, right, plotW, band, plotH, y0, y, inYs, outYs, xs, stripY, height };
  }, [buckets, compact, currency, locale, plotTop, total, width]);

  const { ticks, left, right, plotW, band, plotH, y0, y, inYs, outYs, xs, stripY, height } = geo;
  const inLine = lineParts(xs.map((x, i) => [x, inYs[i]!] as const), buckets);
  const outLine = lineParts(xs.map((x, i) => [x, outYs[i]!] as const), buckets);

  useEffect(() => {
    const el = bubbleRef.current;
    if (!el) return;
    const read = () => {
      const w = el.offsetWidth;
      const h = el.offsetHeight;
      setMeasured((prev) => (w > 0 && h > 0 && (!prev || prev.row !== rowLayout || Math.abs(prev.w - w) > 1 || Math.abs(prev.h - h) > 1) ? { w, h, row: rowLayout } : prev));
    };
    read();
    if (typeof ResizeObserver === "undefined") return;
    const observer = new ResizeObserver(read);
    observer.observe(el);
    return () => observer.disconnect();
  }, [rowLayout, sel, period, currency, width]);

  const bubbleMin = width - left >= bubbleSize.w ? left : 0;
  const bubbleMax = rowLayout ? left + plotW : width;
  const bubbleLeft = Math.min(Math.max(xs[sel]! - bubbleSize.w / 2, bubbleMin), Math.max(bubbleMin, bubbleMax - bubbleSize.w));

  const labelText = (b: Bucket): string => {
    if (period === "month") return monthOnly(b.startMs, locale);
    return compact ? dayOnly(b.startMs, locale) : dayText(b.startMs, locale);
  };
  const charW = compact ? 6.4 : 6.9;
  const bareWidths = buckets.map((b) => labelText(b).length * charW);
  const labelWidths = buckets.map((b, i) => bareWidths[i]! + (b.partial ? 17.5 : 0));
  const labelXs = xs.map((x, i) => Math.min(Math.max(x, labelWidths[i]! / 2), width - labelWidths[i]! / 2));
  const { shown, bare } = planAxis(labelXs, labelWidths, sel, compact ? 5 : 12, bareWidths, SELECTED_LABEL_GAP);
  const netWidths = buckets.map((b) => compactWidth(b.netCents, currency, true));
  const netShown = compact ? [] : planAxis(xs, netWidths, sel, 8).shown;
  const showMonthRow = compact && period === "week";
  const monthLabels: { i: number; text: string }[] = [];
  if (showMonthRow) {
    let lastMonth = "";
    let lastRight = -Infinity;
    shown.forEach((on, i) => {
      if (!on) return;
      const month = monthOnly(buckets[i]!.startMs, locale);
      if (month === lastMonth) return;
      const w = month.length * 6.2;
      if (xs[i]! - w / 2 < lastRight + 6) return;
      monthLabels.push({ i, text: month });
      lastMonth = month;
      lastRight = xs[i]! + w / 2;
    });
  }

  const ends = [
    { kind: "in" as const, name: t("statement.in"), y: inYs[last]! },
    { kind: "out" as const, name: t("statement.out"), y: outYs[last]! },
  ].sort((a, b) => a.y - b.y);
  const gap = 22;
  if (ends[1]!.y - ends[0]!.y < gap) {
    const mid = (ends[0]!.y + ends[1]!.y) / 2;
    ends[0]!.y = mid - gap / 2;
    ends[1]!.y = mid + gap / 2;
  }

  const move = (delta: number) => onSelect(Math.min(last, Math.max(0, sel + delta)));
  const onKey = (event: KeyboardEvent) => {
    const step = event.key === "ArrowLeft" || event.key === "ArrowDown" ? -1 : event.key === "ArrowRight" || event.key === "ArrowUp" ? 1 : 0;
    if (step !== 0) {
      event.preventDefault();
      move(step);
    } else if (event.key === "Home") {
      event.preventDefault();
      onSelect(0);
    } else if (event.key === "End") {
      event.preventDefault();
      onSelect(last);
    }
  };
  const touch = useRef<{ id: number; x: number; y: number; moved: boolean } | undefined>(undefined);
  const indexAt = (clientX: number): number => {
    const box = ref.current?.getBoundingClientRect();
    const x = clientX - (box?.left ?? 0);
    return Math.min(last, Math.max(0, Math.floor((x - left) / band)));
  };

  const state = netState(current.netCents);
  const style: CSSProperties = { height };
  const pos = (css: CSSProperties): CSSProperties => css;
  const chartName = t(period === "week" ? "cash.chartWeek" : "cash.chartMonth");

  return (
    <div className="cf-plotwrap">
      <div
        ref={ref}
        className="cf-plot"
        role="slider"
        tabIndex={0}
        aria-label={chartName}
        aria-orientation="horizontal"
        aria-valuemin={1}
        aria-valuemax={total}
        aria-valuenow={sel + 1}
        aria-valuetext={liveText(current, currency, locale)}
        aria-describedby={hintId}
        data-testid="cashflow-chart"
        data-compact={compact ? "true" : undefined}
        style={style}
        onKeyDown={onKey}
        onPointerDown={(e: PointerEvent<HTMLDivElement>) => {
          if (e.pointerType === "touch") {
            touch.current = { id: e.pointerId, x: e.clientX, y: e.clientY, moved: false };
            return;
          }
          e.currentTarget.setPointerCapture?.(e.pointerId);
          onSelect(indexAt(e.clientX));
        }}
        onPointerMove={(e: PointerEvent) => {
          const start = touch.current;
          if (e.pointerType === "touch") {
            if (!start || start.id !== e.pointerId) return;
            const dx = Math.abs(e.clientX - start.x);
            const dy = Math.abs(e.clientY - start.y);
            if (dx > TOUCH_SLOP && dx > dy) {
              start.moved = true;
              onSelect(indexAt(e.clientX));
            } else if (dy > TOUCH_SLOP) {
              touch.current = undefined;
            }
            return;
          }
          if (e.buttons === 1) onSelect(indexAt(e.clientX));
        }}
        onPointerUp={(e: PointerEvent) => {
          const start = touch.current;
          touch.current = undefined;
          if (e.pointerType === "touch" && start && start.id === e.pointerId && !start.moved) onSelect(indexAt(e.clientX));
        }}
        onPointerCancel={() => {
          touch.current = undefined;
        }}
      >
        <svg width={width} height={height} viewBox={`0 0 ${width} ${height}`} aria-hidden="true" focusable="false">
          <rect className="cf-focus" x={left - 3} y={y0 - plotH - 8} width={plotW + 6 + (compact ? 0 : right - 6)} height={plotH + 16} rx={8} />
          {ticks.map((v) => (
            <line key={v} className={v === 0 ? "cf-base" : "cf-grid"} x1={left} x2={left + plotW} y1={y(v)} y2={y(v)} />
          ))}
          <line className="cf-cross" x1={xs[sel]} x2={xs[sel]} y1={bubbleSize.h} y2={y0} />
          {outLine.solid.map((d) => (
            <path key={d} className="cf-line-out" d={d} />
          ))}
          {outLine.dotted.map((d) => (
            <path key={d} className="cf-line-out-partial" data-partial="true" d={d} />
          ))}
          {inLine.solid.map((d) => (
            <path key={d} className="cf-line-in" d={d} />
          ))}
          {inLine.dotted.map((d) => (
            <path key={d} className="cf-line-in-partial" data-partial="true" d={d} />
          ))}
          <circle className="cf-halo-in" cx={xs[sel]} cy={inYs[sel]} r="11" />
          <circle className="cf-halo-out" cx={xs[sel]} cy={outYs[sel]} r="11" />
          {buckets.map((b, i) => {
            const on = i === sel;
            const r = on ? 5.6 : 4.2;
            return <circle key={`i${b.key}`} className={on ? "cf-mark cf-mark-in cf-on" : "cf-mark cf-mark-in"} data-marker="in" cx={xs[i]} cy={inYs[i]} r={r} />;
          })}
          {buckets.map((b, i) => {
            const on = i === sel;
            const r = on ? 6.4 : 4.8;
            const cx = xs[i]!;
            const cy = outYs[i]!;
            return <polygon key={`o${b.key}`} className={on ? "cf-mark cf-mark-out cf-on" : "cf-mark cf-mark-out"} data-marker="out" points={`${cx},${cy - r} ${cx + r},${cy} ${cx},${cy + r} ${cx - r},${cy}`} />;
          })}
          {buckets.map((b, i) => {
            const kind = netState(b.netCents);
            const base = Math.min(TRI, Math.max(TRI_FLOOR, (band * TRI_FILL) / 2));
            const r = i === sel ? Math.min(TRI_SELECTED, base + 1) : base;
            const cx = xs[i]!;
            const className = b.partial ? "cf-net cf-net-partial" : "cf-net";
            if (kind === "even") return <rect key={`t${b.key}`} className={className} data-net="zero" data-key={b.key} x={cx - r} y={stripY - 1.75} width={r * 2} height={3.5} rx={1.75} />;
            const up = kind === "surplus";
            const points = up ? `${cx},${stripY - r} ${cx + r},${stripY + r * 0.8} ${cx - r},${stripY + r * 0.8}` : `${cx},${stripY + r} ${cx + r},${stripY - r * 0.8} ${cx - r},${stripY - r * 0.8}`;
            return <polygon key={`t${b.key}`} className={className} data-net={up ? "pos" : "neg"} data-key={b.key} points={points} strokeLinejoin="round" />;
          })}
          {buckets.map((b, i) => (
            <rect key={`c${b.key}`} className="cf-col" data-testid={`cashflow-col-${i}`} x={xs[i]! - band / 2} y={plotTop} width={band} height={height - plotTop} />
          ))}
        </svg>

        {ticks.map((v) => (
          <span key={v} className="cf-ylab" aria-hidden="true" data-testid={`cashflow-ytick-${v}`} style={pos({ top: y(v) - 8, left: 0, width: left - 10 })}>
            <CompactMoney value={fromCents(v)} currency={currency} />
          </span>
        ))}

        {buckets.map((b, i) =>
          shown[i] ? (
            <span key={b.key} className="cf-xlab" aria-hidden="true" data-selected={i === sel ? "true" : undefined} data-partial={b.partial && !bare[i] ? "true" : undefined} style={pos({ left: labelXs[i], top: y0 + 10 })}>
              {labelText(b)}
              {b.partial && !bare[i] && <span className="cf-ast">*</span>}
            </span>
          ) : null,
        )}
        {monthLabels.map(({ i, text }) => (
          <span key={`m${i}`} className="cf-xlab cf-xmonth" aria-hidden="true" style={pos({ left: xs[i]!, top: y0 + 29 })}>
            {text}
          </span>
        ))}

        <span className="cf-ylab cf-striplab" aria-hidden="true" style={pos({ top: stripY - 8, left: 0, width: left - 8 })}>
          {t("cash.net")}
        </span>
        {buckets.map((b, i) =>
          netShown[i] ? (
            <span key={`n${b.key}`} className="cf-netlab" aria-hidden="true" data-selected={i === sel ? "true" : undefined} data-testid={`cashflow-netlab-${i}`} style={pos({ left: xs[i], top: stripY + 12 })}>
              <CompactMoney value={fromCents(b.netCents)} currency={currency} signed />
            </span>
          ) : null,
        )}

        {!compact &&
          ends.map((e) => (
            <span key={e.kind} className="cf-endlab" aria-hidden="true" data-series={e.kind} style={pos({ left: xs[last]! + 16, top: e.y - 9 })}>
              <Glyph kind={e.kind} width={12} />
              {e.name}
            </span>
          ))}

        <div ref={bubbleRef} className="cf-bubble" data-testid="cashflow-bubble" data-layout={rowLayout ? "row" : "grid"} aria-hidden="true" style={pos({ left: bubbleLeft, top: 0 })}>
          <div className="cf-bubble-title">
            <span data-testid="cashflow-bubble-title">{periodTitle(current, locale)}</span>
            {current.partial && <span className="cf-flag">{t("cash.partial")}</span>}
            <span className="cf-state" data-state={state}>
              <NetMark state={state} />
              {stateText(current.netCents)}
            </span>
          </div>
          <div className="cf-bubble-grid">
            <div className="cf-bubble-cell">
              <span className="cf-bubble-key">
                <Glyph kind="in" width={20} />
                {t("statement.in")}
              </span>
              <Amount value={fromCents(current.inCents)} currency={currency} size="md" testId="cashflow-bubble-in" />
            </div>
            <div className="cf-bubble-cell">
              <span className="cf-bubble-key">
                <Glyph kind="out" width={20} />
                {t("statement.out")}
              </span>
              <Amount value={fromCents(current.outCents)} currency={currency} size="md" testId="cashflow-bubble-out" />
            </div>
            <div className="cf-bubble-cell">
              <span className="cf-bubble-key">{t("cash.net")}</span>
              <Amount value={fromCents(current.netCents)} currency={currency} size="md" signed testId="cashflow-bubble-net" />
            </div>
          </div>
        </div>
      </div>

      <p className="sr" id={hintId}>
        {t(period === "week" ? "cash.hintWeek" : "cash.hintMonth")}
      </p>

      <div className="sr">
        <table data-testid="cashflow-table">
          <caption>{t(period === "week" ? "cash.tableWeek" : "cash.tableMonth")}</caption>
          <thead>
            <tr>
              <th scope="col">{t("cash.colPeriod")}</th>
              <th scope="col">{t("statement.in")}</th>
              <th scope="col">{t("statement.out")}</th>
              <th scope="col">{t("cash.net")}</th>
              <th scope="col">{t("cash.colState")}</th>
            </tr>
          </thead>
          <tbody>
            {buckets.map((b, i) => (
              <tr key={b.key} aria-current={i === sel ? "true" : undefined}>
                <th scope="row">
                  {periodTitle(b, locale)}
                  {b.partial ? `, ${t("cash.partial")}` : ""}
                </th>
                <td>{formatMoney(fromCents(b.inCents), currency)}</td>
                <td>{formatMoney(fromCents(b.outCents), currency)}</td>
                <td>{signedText(b.netCents, currency)}</td>
                <td>{stateText(b.netCents)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  );
}

export function Legend({ children }: { children?: ReactNode }) {
  return (
    <div className="cf-legend">
      <span className="cf-legend-key">
        <Glyph kind="in" width={30} />
        {t("statement.in")}
      </span>
      <span className="cf-legend-key">
        <Glyph kind="out" width={30} />
        {t("statement.out")}
      </span>
      <span className="cf-legend-key" data-testid="legend-surplus">
        <NetMark state="surplus" size={12} />
        {t("cash.surplus")}
      </span>
      <span className="cf-legend-key" data-testid="legend-shortfall">
        <NetMark state="shortfall" size={12} />
        {t("cash.shortfall")}
      </span>
      <span className="cf-legend-key" data-testid="legend-even">
        <NetMark state="even" size={12} />
        {t("cash.even")}
      </span>
      {children}
    </div>
  );
}

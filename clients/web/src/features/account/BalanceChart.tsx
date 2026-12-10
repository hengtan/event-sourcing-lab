import { extent } from "d3-array";
import { scaleLinear } from "d3-scale";
import { area, curveMonotoneX, line } from "d3-shape";
import { useEffect, useId, useRef, useState, type KeyboardEvent, type PointerEvent } from "react";
import { t } from "../../lib/i18n";
import { formatMoney, fromCents, localeFor } from "../../lib/money";
import type { DayBucket } from "../../lib/series";
import { Amount } from "../../ui";
import { kindOf, labelFor } from "./model";

interface Props {
  buckets: readonly DayBucket[];
  currency: string;
  selected: number | undefined;
  onSelect: (index: number | undefined) => void;
  label: string;
  merchants?: ReadonlyMap<number, string>;
}

const PAD_L = 64;
const PAD_R = 10;
const PLOT_TOP = 12;
const PLOT_H = 148;
const STRIP_TOP = 180;
const STRIP_H = 40;
const AXIS_Y = 252;
const HEIGHT = 260;
const TIP_W = 224;

function useWidth(): [React.RefObject<HTMLDivElement | null>, number] {
  const ref = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(640);
  useEffect(() => {
    const node = ref.current;
    if (!node) return;
    setWidth(Math.max(280, Math.round(node.getBoundingClientRect().width)) || 640);
    if (typeof ResizeObserver === "undefined") return;
    const observer = new ResizeObserver(([entry]) => {
      const next = Math.round(entry?.contentRect.width ?? 0);
      if (next > 0) setWidth(Math.max(280, next));
    });
    observer.observe(node);
    return () => observer.disconnect();
  }, []);
  return [ref, width];
}

function shortDay(ms: number, now: boolean): string {
  if (now) return t("chart.today");
  const parts = new Intl.DateTimeFormat(localeFor(), { day: "numeric", month: "short" }).formatToParts(new Date(ms));
  const day = parts.find((p) => p.type === "day")?.value ?? "";
  const month = (parts.find((p) => p.type === "month")?.value ?? "").replace(/\.$/, "");
  return localeFor().startsWith("en") ? `${month} ${day}` : `${day} ${month}`;
}

const longDay = (ms: number): string => new Intl.DateTimeFormat(localeFor(), { day: "numeric", month: "long" }).format(new Date(ms));

export function BalanceChart({ buckets, currency, selected, onSelect, label, merchants }: Props) {
  const [ref, width] = useWidth();
  const uid = useId();
  const [hover, setHover] = useState<number>();
  const [focused, setFocused] = useState(false);
  const last = buckets.length - 1;
  const live = selected === undefined || selected >= last;
  const current = live ? last : selected;
  const active = hover ?? (focused || !live ? current : undefined);

  const plotW = Math.max(1, width - PAD_L - PAD_R);
  const x = scaleLinear().domain([0, Math.max(1, last)]).range([PAD_L, PAD_L + plotW]);
  const [lo = 0, hi = 0] = extent(buckets.map((b) => b.closeCents));
  const spread = hi - lo;
  const margin = spread === 0 ? Math.max(Math.abs(hi) * 0.1, 1000) : spread * 0.12;
  const y = scaleLinear().domain([lo >= 0 ? 0 : lo - margin, hi + margin]).range([PLOT_TOP + PLOT_H, PLOT_TOP]).nice(2);
  const [d0 = 0, d1 = 0] = y.domain();
  const ticks = [d0, (d0 + d1) / 2, d1];
  const compact = new Intl.NumberFormat(localeFor(), { notation: "compact", maximumFractionDigits: 1 });

  const points = buckets.map((b, i) => [x(i), y(b.closeCents)] as [number, number]);
  const stroke = line<[number, number]>().curve(curveMonotoneX)(points) ?? "";
  const fill = area<[number, number]>().curve(curveMonotoneX).x((p) => p[0]).y0(PLOT_TOP + PLOT_H).y1((p) => p[1])(points) ?? "";

  const maxMove = Math.max(1, ...buckets.map((b) => Math.max(b.inCents, b.outCents)));
  const barW = Math.max(2, Math.min(14, (plotW / Math.max(1, last)) * 0.5));
  const mid = STRIP_TOP + STRIP_H / 2;
  const half = STRIP_H / 2 - 2;

  const axisTicks = [0, 1, 2, 3, 4].map((k) => Math.round((last * k) / 4)).filter((v, i, all) => all.indexOf(v) === i);

  const indexAt = (clientX: number): number => {
    const box = ref.current?.getBoundingClientRect();
    const px = clientX - (box?.left ?? 0);
    return Math.min(last, Math.max(0, Math.round(x.invert(px))));
  };

  const commit = (index: number) => onSelect(index >= last ? undefined : Math.max(0, index));

  const onKey = (event: KeyboardEvent) => {
    const step = event.key === "ArrowLeft" || event.key === "ArrowDown" ? -1 : event.key === "ArrowRight" || event.key === "ArrowUp" ? 1 : event.key === "PageDown" ? -7 : event.key === "PageUp" ? 7 : 0;
    if (step !== 0) {
      event.preventDefault();
      commit(Math.min(last, Math.max(0, current + step)));
    } else if (event.key === "Home") {
      event.preventDefault();
      commit(0);
    } else if (event.key === "End" || event.key === "Escape") {
      event.preventDefault();
      onSelect(undefined);
    }
  };

  const bucket = active === undefined ? undefined : buckets[active];
  const valueText = (i: number): string => {
    const b = buckets[i];
    return b ? t("chart.valueText", { date: i === last ? t("chart.today") : longDay(b.day), amount: formatMoney(fromCents(b.closeCents), currency) }) : "";
  };
  const tipLeft = active === undefined ? 0 : x(active) + 16 + TIP_W > width ? x(active) - 16 - TIP_W : x(active) + 16;
  const tipMove = bucket?.last;
  const tipMerchant = tipMove ? merchants?.get(tipMove.index) : undefined;
  const pastId = `${uid}-past`;
  const futureId = `${uid}-future`;
  const gradientId = `${uid}-fill`;
  const split = x(current);

  return (
    <div
      ref={ref}
      className="chart"
      role="slider"
      tabIndex={0}
      aria-label={label}
      aria-valuemin={0}
      aria-valuemax={last}
      aria-valuenow={current}
      aria-valuetext={valueText(current)}
      aria-orientation="horizontal"
      data-testid="balance-chart"
      onKeyDown={onKey}
      onFocus={() => setFocused(true)}
      onBlur={() => setFocused(false)}
      onPointerMove={(e: PointerEvent) => setHover(indexAt(e.clientX))}
      onPointerLeave={() => setHover(undefined)}
      onClick={(e) => commit(indexAt(e.clientX))}
    >
      <svg width={width} height={HEIGHT} viewBox={`0 0 ${width} ${HEIGHT}`} aria-hidden="true" focusable="false">
        <defs>
          <linearGradient id={gradientId} x1="0" x2="0" y1="0" y2="1">
            <stop offset="0" className="chart-stop" />
            <stop offset="1" className="chart-stop chart-stop-end" />
          </linearGradient>
          <clipPath id={pastId}><rect x={0} y={0} width={split} height={HEIGHT} /></clipPath>
          <clipPath id={futureId}><rect x={split} y={0} width={Math.max(0, width - split)} height={HEIGHT} /></clipPath>
        </defs>
        {ticks.map((v) => (
          <g key={v}>
            <line className="chart-grid" x1={PAD_L} x2={PAD_L + plotW} y1={y(v)} y2={y(v)} />
            <text className="chart-tick" x={0} y={y(v) + 4}>{compact.format(fromCents(v))}</text>
          </g>
        ))}
        <g key={buckets.length} className="chart-draw">
          <g clipPath={live ? undefined : `url(#${pastId})`}>
            <path d={fill} fill={`url(#${gradientId})`} className="chart-area" />
            <path d={stroke} className="chart-line" pathLength={1} />
          </g>
          {!live && (
            <g clipPath={`url(#${futureId})`} className="chart-future">
              <path d={stroke} className="chart-line" />
            </g>
          )}
        </g>
        <line className="chart-base" x1={PAD_L} x2={PAD_L + plotW} y1={mid} y2={mid} />
        <text className="chart-tick" x={0} y={mid - 8}>{t("statement.in")}</text>
        <text className="chart-tick" x={0} y={mid + 16}>{t("statement.out")}</text>
        <g className={live ? undefined : "chart-future-bars"}>
          {buckets.map((b, i) => (
            <g key={b.day} opacity={!live && i > current ? 0.35 : 1}>
              {b.inCents > 0 && <rect className="bar-in" x={x(i) - barW / 2} y={mid - Math.max(2, (b.inCents / maxMove) * half)} width={barW} height={Math.max(2, (b.inCents / maxMove) * half)} rx={1} />}
              {b.outCents > 0 && <rect className="bar-out" x={x(i) - barW / 2} y={mid} width={barW} height={Math.max(2, (b.outCents / maxMove) * half)} rx={1} />}
            </g>
          ))}
        </g>
        {axisTicks.map((i) => (
          <text key={i} className="chart-tick" x={x(i)} y={AXIS_Y} textAnchor={i === 0 ? "start" : i === last ? "end" : "middle"}>{shortDay(buckets[i]!.day, i === last)}</text>
        ))}
        {active !== undefined && (
          <g>
            <line className="chart-cross" x1={x(active)} x2={x(active)} y1={PLOT_TOP - 4} y2={STRIP_TOP + STRIP_H} />
            <circle className="chart-dot" cx={x(active)} cy={y(buckets[active]!.closeCents)} r={5} />
          </g>
        )}
        {active === undefined && (
          <g>
            <circle className="chart-halo" cx={x(last)} cy={y(buckets[last]!.closeCents)} r={9} />
            <circle className="chart-end" cx={x(last)} cy={y(buckets[last]!.closeCents)} r={4} />
          </g>
        )}
      </svg>
      {bucket && active !== undefined && (
        <div className="chart-tip" aria-hidden="true" style={{ left: tipLeft }}>
          <span className="chart-tip-date">{active === last ? `${t("chart.today")}, ${longDay(bucket.day)}` : longDay(bucket.day)}</span>
          <Amount value={fromCents(bucket.closeCents)} currency={currency} size="lg" />
          {tipMove ? (
            <span className="chart-tip-move">
              <Amount value={fromCents(tipMove.cents)} currency={currency} size="sm" signed />
              <span>{tipMerchant ?? labelFor(kindOf(tipMove))}</span>
            </span>
          ) : (
            <span className="chart-tip-move">{t("chart.noMoves")}</span>
          )}
        </div>
      )}
    </div>
  );
}

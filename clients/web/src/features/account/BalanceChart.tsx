import { extent } from "d3-array";
import { scaleLinear, scaleTime } from "d3-scale";
import { area, curveStepAfter, line } from "d3-shape";
import { ArrowDown, ArrowUp } from "lucide-react";
import { useEffect, useId, useMemo, useRef, useState, type KeyboardEvent, type PointerEvent } from "react";
import { t } from "../../lib/i18n";
import { movementAtPosition, type History, type Movement } from "../../lib/history";
import { formatMoney, fromCents, localeFor } from "../../lib/money";
import { Amount } from "../../ui";
import { dateTime } from "./BalanceHero";
import { kindOf, labelFor } from "./model";

interface Props {
  history: History;
  currency: string;
  selected: number | undefined;
  onSelect: (position: number | undefined) => void;
  label: string;
  merchants?: ReadonlyMap<number, string>;
}

const PLOT_TOP = 16;
const PLOT_H = 176;
const AXIS_Y = PLOT_TOP + PLOT_H + 24;
const LEGEND_TOP = AXIS_Y + 18;
const STRIP_TOP = LEGEND_TOP + 34;
const STRIP_H = 60;
const HEIGHT = STRIP_TOP + STRIP_H + 4;
const TIP_W = 232;
const TIP_H = 86;
const DAY = 86_400_000;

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

function shortDay(ms: number): string {
  const parts = new Intl.DateTimeFormat(localeFor(), { day: "numeric", month: "short" }).formatToParts(new Date(ms));
  const day = parts.find((p) => p.type === "day")?.value ?? "";
  const month = (parts.find((p) => p.type === "month")?.value ?? "").replace(/\.$/, "");
  return localeFor().startsWith("en") ? `${month} ${day}` : `${day} ${month}`;
}

const clock = (ms: number): string => new Intl.DateTimeFormat(localeFor(), { hour: "2-digit", minute: "2-digit" }).format(new Date(ms));

export const longDate = (ms: number): string => new Intl.DateTimeFormat(localeFor(), { day: "numeric", month: "long" }).format(new Date(ms));

export function BalanceChart({ history, currency, selected, onSelect, label, merchants }: Props) {
  const [ref, width] = useWidth();
  const uid = useId();
  const [hover, setHover] = useState<number>();
  const [focused, setFocused] = useState(false);
  const { movements, start, end, openingCents } = history;
  const last = movements.length - 1;

  const compact = useMemo(() => new Intl.NumberFormat(localeFor(currency), { style: "currency", currency, notation: "compact", maximumFractionDigits: 1 }), [currency]);

  if (last < 0) {
    return (
      <div className="chart-empty" data-testid="balance-chart-empty">
        <strong>{t("chart.emptyTitle")}</strong>
        <span>{t("chart.emptyBody")}</span>
      </div>
    );
  }

  const balances = [openingCents, ...movements.map((m) => m.balanceCents)];
  const [rawLo = 0, rawHi = 0] = extent(balances);
  const lo = Math.min(rawLo, 0);
  const hi = Math.max(rawHi, 0);
  const pad = (hi - lo || 1000) * 0.08;
  const y = scaleLinear().domain([lo < 0 ? lo - pad : 0, hi + pad]).range([PLOT_TOP + PLOT_H, PLOT_TOP]).nice(4);
  const yTicks = y.ticks(4);
  const labels = yTicks.map((v) => compact.format(fromCents(v)));
  const padLeft = Math.min(104, Math.max(44, Math.max(...labels.map((l) => l.length)) * 7.4 + 14));
  const padRight = 14;
  const plotW = Math.max(1, width - padLeft - padRight);
  const x = scaleLinear().domain([start, end]).range([padLeft, padLeft + plotW]);
  const baseY = y(Math.max(y.domain()[0] ?? 0, Math.min(0, hi)));

  const days = (end - start) / DAY;
  const wanted = Math.max(2, Math.min(8, Math.floor(plotW / 84)));
  const stepDays = [1, 2, 3, 7, 14, 30].find((n) => n >= days / wanted) ?? 30;
  const xTicks: Date[] = [];
  if (days >= 2) {
    const first = new Date(start);
    for (let d = new Date(first.getFullYear(), first.getMonth(), first.getDate() + 1); d.getTime() < end - DAY / 2; d = new Date(d.getFullYear(), d.getMonth(), d.getDate() + stepDays)) xTicks.push(d);
  } else {
    xTicks.push(...scaleTime().domain([new Date(start), new Date(end)]).ticks(wanted));
  }
  const tickText = (ms: number): string => (days >= 2 ? shortDay(ms) : clock(ms));

  const path: [number, number][] = [[x(start), y(openingCents)], ...movements.map((m) => [x(m.time), y(m.balanceCents)] as [number, number]), [x(end), y(movements[last]!.balanceCents)]];
  const stroke = line<[number, number]>().curve(curveStepAfter)(path) ?? "";
  const fill = area<[number, number]>().curve(curveStepAfter).x((p) => p[0]).y0(baseY).y1((p) => p[1])(path) ?? "";

  const dense = movements.length * 14 > plotW;
  const dayOf = (ms: number): number => new Date(new Date(ms).getFullYear(), new Date(ms).getMonth(), new Date(ms).getDate()).getTime();
  const marked = dense ? movements.filter((m, i) => movements[i + 1] === undefined || dayOf(movements[i + 1]!.time) !== dayOf(m.time)) : movements;

  const maxFlow = Math.max(1, ...history.flows.map((f) => Math.max(f.inCents, f.outCents)));
  const dayPx = (plotW * DAY) / Math.max(DAY, end - start);
  const barW = Math.max(3, Math.min(16, dayPx * 0.56));
  const mid = STRIP_TOP + STRIP_H / 2;
  const half = STRIP_H / 2 - 3;

  const position = selected === undefined ? last : Math.max(0, movementAtPosition(history, selected));
  const live = selected === undefined || position >= last;
  const nearest = (clientX: number): number => {
    const box = ref.current?.getBoundingClientRect();
    const px = clientX - (box?.left ?? 0);
    let best = 0;
    let gap = Infinity;
    movements.forEach((m, i) => {
      const d = Math.abs(x(m.time) - px);
      if (d < gap) {
        gap = d;
        best = i;
      }
    });
    return best;
  };
  const active = hover ?? (focused || !live ? position : undefined);
  const commit = (index: number) => onSelect(index >= last ? undefined : movements[Math.max(0, index)]!.index);

  const onKey = (event: KeyboardEvent) => {
    const step = event.key === "ArrowLeft" || event.key === "ArrowDown" ? -1 : event.key === "ArrowRight" || event.key === "ArrowUp" ? 1 : event.key === "PageDown" ? -5 : event.key === "PageUp" ? 5 : 0;
    if (step !== 0) {
      event.preventDefault();
      commit(Math.min(last, Math.max(0, position + step)));
    } else if (event.key === "Home") {
      event.preventDefault();
      commit(0);
    } else if (event.key === "End" || event.key === "Escape") {
      event.preventDefault();
      onSelect(undefined);
    }
  };

  const describe = (m: Movement): string => merchants?.get(m.index) ?? labelFor(kindOf(m));
  const valueText = (i: number): string => {
    const m = movements[i];
    if (!m) return "";
    const signed = `${m.cents < 0 ? "−" : "+"}${formatMoney(Math.abs(fromCents(m.cents)), currency)}`;
    return t("chart.valueMove", { date: dateTime(m.at, currency), amount: formatMoney(fromCents(m.balanceCents), currency), move: `${describe(m)} ${signed}` });
  };

  const shown = active === undefined ? undefined : movements[active];
  const tipX = shown ? x(shown.time) : 0;
  const tipLeft = tipX + 16 + TIP_W > width ? tipX - 16 - TIP_W : tipX + 16;
  const tipTop = shown && y(shown.balanceCents) < PLOT_TOP + PLOT_H / 2 ? PLOT_TOP + PLOT_H - TIP_H - 4 : 8;
  const split = x(movements[position]!.time);
  const gradientId = `${uid}-fill`;
  const pastId = `${uid}-past`;
  const futureId = `${uid}-future`;
  const endY = y(movements[last]!.balanceCents);

  return (
    <div
      ref={ref}
      className="chart"
      role="slider"
      tabIndex={0}
      aria-label={label}
      aria-valuemin={0}
      aria-valuemax={last}
      aria-valuenow={position}
      aria-valuetext={valueText(position)}
      aria-orientation="horizontal"
      data-testid="balance-chart"
      style={{ height: HEIGHT }}
      onKeyDown={onKey}
      onFocus={() => setFocused(true)}
      onBlur={() => setFocused(false)}
      onPointerDown={(e: PointerEvent) => setHover(nearest(e.clientX))}
      onPointerMove={(e: PointerEvent) => setHover(nearest(e.clientX))}
      onPointerLeave={() => setHover(undefined)}
      onClick={(e) => commit(nearest(e.clientX))}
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
        {yTicks.map((v, i) => (
          <g key={v}>
            <line className={v === 0 && lo < 0 ? "chart-zero" : "chart-grid"} x1={padLeft} x2={padLeft + plotW} y1={y(v)} y2={y(v)} />
            <text className="chart-tick" x={padLeft - 10} y={y(v) + 4} textAnchor="end">{labels[i]}</text>
          </g>
        ))}
        <g className="chart-draw">
          <g clipPath={live ? undefined : `url(#${pastId})`}>
            <path d={fill} fill={`url(#${gradientId})`} className="chart-area" />
            <path d={stroke} className="chart-line" />
          </g>
          {!live && (
            <g clipPath={`url(#${futureId})`} className="chart-future">
              <path d={stroke} className="chart-line" />
            </g>
          )}
        </g>
        <g>
          {marked.map((m) => (
            <circle key={m.index} className="chart-mark" cx={x(m.time)} cy={y(m.balanceCents)} r={3} opacity={!live && m.index > (movements[position]?.index ?? 0) ? 0.4 : 1} />
          ))}
        </g>
        {xTicks.map((d) => (
          <text key={d.getTime()} className="chart-tick" x={x(d.getTime())} y={AXIS_Y} textAnchor="middle">{tickText(d.getTime())}</text>
        ))}
        <line className="chart-base" x1={padLeft} x2={padLeft + plotW} y1={mid} y2={mid} />
        <g className={live ? undefined : "chart-future-bars"}>
          {history.flows.map((f) => {
            const cx = x((f.from + f.to) / 2);
            const upH = f.inCents > 0 ? Math.max(3, (f.inCents / maxFlow) * half) : 0;
            const downH = f.outCents > 0 ? Math.max(3, (f.outCents / maxFlow) * half) : 0;
            return (
              <g key={f.day} opacity={!live && f.from > (movements[position]?.time ?? 0) ? 0.4 : 1}>
                {upH > 0 && <rect className="bar-in" x={cx - barW / 2} y={mid - upH - 1} width={barW} height={upH} rx={2} />}
                {downH > 0 && <rect className="bar-out" x={cx - barW / 2} y={mid + 1} width={barW} height={downH} rx={2} />}
              </g>
            );
          })}
        </g>
        {shown && (
          <g>
            <line className="chart-cross" x1={x(shown.time)} x2={x(shown.time)} y1={PLOT_TOP - 4} y2={STRIP_TOP + STRIP_H} />
            <circle className="chart-halo" cx={x(shown.time)} cy={y(shown.balanceCents)} r={9} />
            <circle className="chart-dot" cx={x(shown.time)} cy={y(shown.balanceCents)} r={5} />
          </g>
        )}
        {active === undefined && (
          <g>
            <circle className="chart-halo" cx={x(end)} cy={endY} r={9} />
            <circle className="chart-end" cx={x(end)} cy={endY} r={4} />
          </g>
        )}
      </svg>
      <div className="chart-legend" aria-hidden="true" style={{ left: padLeft, top: LEGEND_TOP }}>
        <span className="chart-key"><ArrowUp size={14} className="key-in" />{t("statement.in")}</span>
        <span className="chart-key"><ArrowDown size={14} className="key-out" />{t("statement.out")}</span>
      </div>
      {shown && active !== undefined && (
        <div className="chart-tip" aria-hidden="true" style={{ left: Math.max(0, tipLeft), top: tipTop }}>
          <span className="chart-tip-date">{dateTime(shown.at, currency)}</span>
          <Amount value={fromCents(shown.balanceCents)} currency={currency} size="lg" />
          <span className="chart-tip-move">
            <Amount value={fromCents(shown.cents)} currency={currency} size="sm" signed />
            <span>{describe(shown)}</span>
          </span>
        </div>
      )}
    </div>
  );
}

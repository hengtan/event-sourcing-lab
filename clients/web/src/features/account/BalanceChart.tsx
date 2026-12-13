import { extent } from "d3-array";
import { scaleLinear, scaleTime } from "d3-scale";
import { area, curveStepAfter, line } from "d3-shape";
import { Fragment, useEffect, useId, useRef, useState, type KeyboardEvent, type PointerEvent } from "react";
import { t } from "../../lib/i18n";
import { clusterMovements, type Cluster, type History, type Movement } from "../../lib/history";
import { compactMoneyParts, formatMoney, fromCents, localeFor } from "../../lib/money";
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
const STRIP_TOP = AXIS_Y + 22;
const STRIP_H = 64;
const HEIGHT = STRIP_TOP + STRIP_H + 4;
const TIP_W = 232;
const TIP_H = 90;
const ROW_H = 22;
const MAX_ROWS = 5;
const GAP = 15;
const DAY = 86_400_000;
const COMPACT_BELOW = 560;
const TIP_GAP = 12;

interface TipArgs {
  x: number;
  py: number;
  width: number;
  tipH: number;
  clusters: readonly Cluster[];
  y: (cents: number) => number;
}

function placeTip({ x: cursor, py, width, tipH, clusters, y }: TipArgs): { left: number; top: number } {
  const lefts = [cursor + 16, cursor - 16 - TIP_W].map((v) => Math.min(Math.max(0, v), Math.max(0, width - TIP_W)));
  const bottom = PLOT_TOP + PLOT_H - tipH - 4;
  const tops = py < PLOT_TOP + PLOT_H / 2 ? [Math.max(4, bottom), 8] : [8, Math.max(4, bottom)];
  const stepY = (px: number): number => {
    let found = clusters[0]!;
    for (const c of clusters) if (c.x <= px) found = c;
    return y(px < clusters[0]!.x ? clusters[0]!.balanceCents : found.balanceCents);
  };
  const hits = (left: number, top: number): number => {
    let n = 0;
    for (let px = left; px <= left + TIP_W; px += 4) {
      const py2 = stepY(px);
      if (py2 >= top - 6 && py2 <= top + tipH + 6) n++;
    }
    for (let i = 1; i < clusters.length; i++) {
      const c = clusters[i]!;
      if (c.x < left - 2 || c.x > left + TIP_W + 2) continue;
      const a = y(clusters[i - 1]!.balanceCents);
      const b = y(c.balanceCents);
      if (Math.max(a, b) >= top - 6 && Math.min(a, b) <= top + tipH + 6) n += 3;
    }
    return n;
  };
  let best = { left: lefts[0]!, top: tops[0]!, score: Infinity };
  for (const top of tops) {
    for (const left of lefts) {
      const score = hits(left, top);
      if (score < best.score) best = { left, top, score };
    }
  }
  return { left: best.left, top: best.top };
}

export function useWidth(): [React.RefObject<HTMLDivElement | null>, number] {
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
  const phone = width < COMPACT_BELOW;

  if (movements.length === 0) {
    return (
      <div className="chart-empty" data-testid="balance-chart-empty">
        <strong>{t("chart.emptyTitle")}</strong>
        <span>{t("chart.emptyBody")}</span>
      </div>
    );
  }

  const balances = [openingCents, ...movements.map((m) => m.balanceCents)];
  const [rawLo = 0, rawHi = 0] = extent(balances);
  const spread = rawHi - rawLo;
  const tight = rawLo > 0 && rawLo >= rawHi * 0.15;
  const lo = tight ? rawLo : Math.min(rawLo, 0);
  const hi = tight ? rawHi : Math.max(rawHi, 0);
  const pad = tight ? Math.max(spread, rawHi * 0.02) * 0.18 : (hi - lo || 1000) * 0.08;
  const floor = tight ? Math.max(0, lo - pad) : lo < 0 ? lo - pad : 0;
  const scale = scaleLinear().domain([floor, hi + pad]).range([PLOT_TOP + PLOT_H, PLOT_TOP]);
  const y = tight ? scale : scale.nice(phone ? 3 : 4);
  const yTicks = y.ticks(phone ? 3 : 4);
  const tickParts = yTicks.map((v) => compactMoneyParts(fromCents(v), currency));
  const labels = tickParts.map((parts) => parts.map((p) => p.text).join(""));
  const padLeft = Math.min(104, Math.max(44, Math.max(...labels.map((l) => l.length)) * 7.4 + 14));
  const padRight = 22;
  const plotW = Math.max(1, width - padLeft - padRight);
  const x = scaleLinear().domain([start, end]).range([padLeft, padLeft + plotW]);
  const baseY = tight ? PLOT_TOP + PLOT_H : y(Math.max(y.domain()[0] ?? 0, Math.min(0, hi)));

  const clusters = clusterMovements(movements, openingCents, x, GAP);
  const last = clusters.length - 1;

  const days = (end - start) / DAY;
  const wanted = Math.max(3, Math.min(8, Math.floor(plotW / 84)));
  const stepDays = [1, 2, 3, 7, 14, 30].find((n) => n >= days / wanted) ?? 30;
  const xTicks: Date[] = [];
  if (days >= 2) {
    const first = new Date(start);
    for (let d = new Date(first.getFullYear(), first.getMonth(), first.getDate() + 1); d.getTime() < end - DAY / 2; d = new Date(d.getFullYear(), d.getMonth(), d.getDate() + stepDays)) xTicks.push(d);
  } else {
    xTicks.push(...scaleTime().domain([new Date(start), new Date(end)]).ticks(wanted));
  }
  const tickText = (ms: number): string => (days >= 2 ? shortDay(ms) : clock(ms));

  const path: [number, number][] = [[x(start), y(openingCents)], ...clusters.map((c) => [c.x, y(c.balanceCents)] as [number, number]), [x(end), y(clusters[last]!.balanceCents)]];
  const stroke = line<[number, number]>().curve(curveStepAfter)(path) ?? "";
  const fill = area<[number, number]>().curve(curveStepAfter).x((p) => p[0]).y0(baseY).y1((p) => p[1])(path) ?? "";

  const maxFlow = Math.max(1, ...clusters.map((c) => Math.max(c.inCents, c.outCents)));
  const closest = clusters.reduce((n, c, i) => (i === 0 ? n : Math.min(n, c.x - clusters[i - 1]!.x)), plotW);
  const barW = Math.max(3, Math.min(10, closest * 0.5));
  const mid = STRIP_TOP + STRIP_H / 2;
  const half = STRIP_H / 2 - 3;

  const lastLine = movements[movements.length - 1]!.index;
  const clusterOf = (line: number): number => {
    let found = 0;
    clusters.forEach((c, i) => {
      if (c.movements[0]!.index <= line) found = i;
    });
    return found;
  };
  const position = selected === undefined ? last : clusterOf(selected);
  const live = selected === undefined || selected >= lastLine || position >= last;
  const nearest = (clientX: number): number => {
    const box = ref.current?.getBoundingClientRect();
    const px = clientX - (box?.left ?? 0);
    let best = 0;
    let gap = Infinity;
    clusters.forEach((c, i) => {
      const d = Math.abs(c.x - px);
      if (d < gap) {
        gap = d;
        best = i;
      }
    });
    return best;
  };
  const active = hover ?? (focused || !live ? position : undefined);
  const commit = (index: number) => {
    const target = clusters[Math.max(0, index)]!;
    onSelect(index >= last ? undefined : target.movements[target.movements.length - 1]!.index);
  };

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
  const signedText = (cents: number): string => `${cents < 0 ? "−" : "+"}${formatMoney(Math.abs(fromCents(cents)), currency)}`;
  const valueText = (i: number): string => {
    const c = clusters[i];
    if (!c) return "";
    const date = dateTime(new Date(c.time).toISOString(), currency);
    const amount = formatMoney(fromCents(c.balanceCents), currency);
    if (c.movements.length > 1) return t("chart.valueCluster", { date, amount, count: c.movements.length });
    const m = c.movements[0]!;
    return t("chart.valueMove", { date, amount, move: `${describe(m)} ${signedText(m.cents)}` });
  };

  const shown = active === undefined ? undefined : clusters[active];
  const many = shown !== undefined && shown.movements.length > 1;
  const rows = shown ? Math.min(MAX_ROWS, shown.movements.length) : 0;
  const tipH = TIP_H + (many ? 28 + rows * ROW_H + (shown.movements.length > MAX_ROWS ? ROW_H : 0) : 0);
  const placement = shown ? placeTip({ x: shown.x, py: y(shown.balanceCents), width, tipH, clusters, y }) : { left: 0, top: 8 };
  const tipBelow = phone && shown !== undefined && active !== undefined;
  const reserved = phone ? TIP_GAP + TIP_H : 0;
  const split = clusters[position]!.x;
  const gradientId = `${uid}-fill`;
  const pastId = `${uid}-past`;
  const futureId = `${uid}-future`;
  const endY = y(clusters[last]!.balanceCents);
  const beyond = (c: Cluster): boolean => !live && c.x > split;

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
      style={{ height: HEIGHT + (tipBelow ? Math.max(TIP_GAP + tipH, reserved) : reserved) }}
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
            <line className={v === 0 && lo < 0 && !tight ? "chart-zero" : "chart-grid"} x1={padLeft} x2={padLeft + plotW} y1={y(v)} y2={y(v)} />
            <text className="chart-tick" x={padLeft - 10} y={y(v) + 4} textAnchor="end">
              {tickParts[i]!.map((p, k, all) =>
                p.kind === "currency" ? (
                  <Fragment key={k}>
                    <tspan className="chart-cu" dy={-1.5}>{p.text}</tspan>
                    {k < all.length - 1 && <tspan dy={1.5} dx={p.side === "pre" && !p.spaced ? 1.5 : 0}>{all[k + 1]!.text}</tspan>}
                  </Fragment>
                ) : all[k - 1]?.kind === "currency" && all[k - 1]?.side === "pre" ? null : (
                  <tspan key={k}>{p.text}</tspan>
                ),
              )}
            </text>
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
          {clusters.map((c) => {
            const n = c.movements.length;
            return (
              <g key={c.movements[0]!.index} className="chart-cluster" opacity={beyond(c) ? 0.4 : 1}>
                {n > 99 ? (
                  <rect className="chart-mark" x={c.x - 14} y={y(c.balanceCents) - 7} width={28} height={14} rx={7} />
                ) : (
                  <circle className="chart-mark" cx={c.x} cy={y(c.balanceCents)} r={n > 1 ? (phone ? 4.5 : 7) : 3} />
                )}
                {n > 1 && !phone && <text className="chart-count" x={c.x} y={y(c.balanceCents) + 3.5} textAnchor="middle">{n > 99 ? "99+" : n}</text>}
              </g>
            );
          })}
        </g>
        {xTicks.map((d) => (
          <text key={d.getTime()} className="chart-tick" x={x(d.getTime())} y={AXIS_Y} textAnchor="middle">{tickText(d.getTime())}</text>
        ))}
        <line className="chart-base" x1={padLeft} x2={padLeft + plotW} y1={mid} y2={mid} />
        <g>
          {clusters.map((c) => {
            const upH = c.inCents > 0 ? Math.max(3, (c.inCents / maxFlow) * half) : 0;
            const downH = c.outCents > 0 ? Math.max(3, (c.outCents / maxFlow) * half) : 0;
            return (
              <g key={c.movements[0]!.index} opacity={beyond(c) ? 0.4 : 1}>
                {upH > 0 && <rect className="bar-in" x={c.x - barW / 2} y={mid - upH - 1} width={barW} height={upH} rx={2} />}
                {downH > 0 && <rect className="bar-out" x={c.x - barW / 2} y={mid + 1} width={barW} height={downH} rx={2} />}
              </g>
            );
          })}
        </g>
        {shown && (
          <g>
            <line className="chart-cross" x1={shown.x} x2={shown.x} y1={PLOT_TOP - 4} y2={STRIP_TOP + STRIP_H} />
            <circle className="chart-halo" cx={shown.x} cy={y(shown.balanceCents)} r={11} />
            <circle className="chart-dot" cx={shown.x} cy={y(shown.balanceCents)} r={many ? 7 : 5} />
          </g>
        )}
        {active === undefined && (
          <g>
            <circle className="chart-halo" cx={x(end)} cy={endY} r={9} />
            <circle className="chart-end" cx={x(end)} cy={endY} r={4} />
          </g>
        )}
      </svg>
      {phone && !(shown && active !== undefined) && (
        <p className="chart-hint" style={{ top: HEIGHT + TIP_GAP }}>{t("chart.hint")}</p>
      )}
      {shown && active !== undefined && (
        <div className="chart-tip" data-below={tipBelow ? "true" : undefined} aria-hidden="true" style={tipBelow ? { left: 0, right: 0, top: HEIGHT + TIP_GAP, width: "auto" } : { left: placement.left, top: placement.top }}>
          <span className="chart-tip-date">{many ? `${t("chart.clusterTitle", { count: shown.movements.length })}, ${dateTime(new Date(shown.time).toISOString(), currency)}` : dateTime(new Date(shown.time).toISOString(), currency)}</span>
          <Amount value={fromCents(shown.balanceCents)} currency={currency} size="lg" />
          {many ? (
            <ul className="chart-tip-list">
              {shown.movements.slice(0, MAX_ROWS).map((m) => (
                <li key={m.index} className="chart-tip-move">
                  <span className="chart-tip-what">{describe(m)}</span>
                  <Amount value={fromCents(m.cents)} currency={currency} size="sm" signed />
                </li>
              ))}
              {shown.movements.length > MAX_ROWS && <li className="chart-tip-more">{t("chart.clusterMore", { count: shown.movements.length - MAX_ROWS })}</li>}
            </ul>
          ) : (
            <span className="chart-tip-move">
              <Amount value={fromCents(shown.movements[0]!.cents)} currency={currency} size="sm" signed />
              <span>{describe(shown.movements[0]!)}</span>
            </span>
          )}
        </div>
      )}
    </div>
  );
}
